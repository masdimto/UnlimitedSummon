using System;
using System.IO;
using System.Reflection;
using System.Text;
using Terraria;
using TerrariaApi.Server;
using TShockAPI;

namespace UnlimitedSummonsPlugin
{
    [ApiVersion(2, 1)]
    public class UnlimitedSummons : TerrariaPlugin
    {
        public override string Name => "UnlimitedSummons";
        public override string Author => "Custom";
        public override Version Version => new Version(1, 2, 0);
        public override string Description => "Minion dan sentry tanpa batas slot (batas slot dibatalkan di server).";

        // ===== PENGATURAN =====
        private static readonly bool UnlimitedMinions = true;     // minion tanpa batas
        private static readonly bool UnlimitedSentries = true;    // sentry tanpa batas
        private const int SentryExpireTicks = 60;                 // sentry yang sisa umurnya <= ini dianggap habis alami
        private static readonly bool ResyncToOwner = true;        // kirim ulang proyektil ke pemilik supaya hidup lagi di layarnya

        private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // Anggota "identity" ditemukan lewat refleksi (nama di versi Terraria ini tidak bisa dipakai langsung saat build)
        private MemberInfo identityMember;

        private int blocked, resynced, notFound, destroyTotal, destroyOther, sentryExpiring, minionRejected, fallbackBlocked;

        public UnlimitedSummons(Main game) : base(game) { }

        public override void Initialize()
        {
            identityMember = FindIdentityMember();
            ServerApi.Hooks.NetGetData.Register(this, OnGetData);
            Commands.ChatCommands.Add(new Command(OnDebug, "unlimiteddebug"));
            Console.WriteLine("[UnlimitedSummons] v" + Version + " loaded, mode: "
                + (identityMember != null ? "identity (" + identityMember.Name + ")" : "fallback (identity tidak ditemukan)"));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.NetGetData.Deregister(this, OnGetData);
                Commands.ChatCommands.RemoveAll(c => c.CommandDelegate == OnDebug);
            }
            base.Dispose(disposing);
        }

        private static MemberInfo FindIdentityMember()
        {
            foreach (string name in new[] { "identity", "Identity" })
            {
                FieldInfo fi = typeof(Projectile).GetField(name, AllFlags);
                if (fi != null && (fi.FieldType == typeof(int) || fi.FieldType == typeof(short))) return fi;

                PropertyInfo pi = typeof(Projectile).GetProperty(name, AllFlags);
                if (pi != null && pi.CanRead && (pi.PropertyType == typeof(int) || pi.PropertyType == typeof(short))) return pi;
            }
            return null;
        }

        private int GetIdentity(Projectile p)
        {
            FieldInfo fi = identityMember as FieldInfo;
            if (fi != null) return Convert.ToInt32(fi.GetValue(p));
            return Convert.ToInt32(((PropertyInfo)identityMember).GetValue(p, null));
        }

        private void OnDebug(CommandArgs e)
        {
            // /unlimiteddebug fields -> daftar anggota Projectile yang namanya mirip "identity"
            if (e.Parameters.Count >= 1 && e.Parameters[0] == "fields")
            {
                StringBuilder sb = new StringBuilder();
                foreach (FieldInfo f in typeof(Projectile).GetFields(AllFlags))
                {
                    string n = f.Name.ToLowerInvariant();
                    if (n.Contains("ident") || n.Contains("uuid"))
                        sb.Append(f.Name).Append(" (").Append(f.FieldType.Name).Append("), ");
                }
                foreach (PropertyInfo pr in typeof(Projectile).GetProperties(AllFlags))
                {
                    string n = pr.Name.ToLowerInvariant();
                    if (n.Contains("ident") || n.Contains("uuid"))
                        sb.Append(pr.Name).Append(" [prop ").Append(pr.PropertyType.Name).Append("], ");
                }
                e.Player.SendInfoMessage("Anggota mirip identity: " + (sb.Length > 0 ? sb.ToString() : "(tidak ada)"));
                return;
            }

            int minions = 0, sentries = 0;
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (!p.active || p.owner != e.Player.Index) continue;
                if (p.sentry) sentries++;
                else if (p.minion || p.minionSlots > 0f) minions++;
            }

            e.Player.SendInfoMessage("[UnlimitedSummons] mode: " + (identityMember != null ? "identity" : "fallback")
                + ", minion aktif: " + minions + ", sentry aktif: " + sentries);
            e.Player.SendInfoMessage("Penghapusan dibatalkan: " + blocked + " (fallback: " + fallbackBlocked
                + "), dikirim ulang: " + resynced + ", tidak ditemukan: " + notFound);
            e.Player.SendInfoMessage("Paket hapus diterima: " + destroyTotal + ", bukan sentry/minion: " + destroyOther
                + ", sentry habis umur: " + sentryExpiring + ", minion ditolak: " + minionRejected);
        }

        // Saat summon baru melebihi slot, CLIENT menghapus summon paling lama lalu mengirim paket
        // "ProjectileDestroy". Paket itu dibatalkan di sini, jadi summon lama tetap hidup di server.
        private void OnGetData(GetDataEventArgs args)
        {
            if (args.Handled || args.MsgID != PacketTypes.ProjectileDestroy) return;

            int who = args.Msg.whoAmI;
            if (who < 0 || who >= Main.maxPlayers) return;

            TSPlayer plr = TShock.Players[who];
            if (plr == null || !plr.Active) return;

            destroyTotal++;

            if (identityMember == null)
            {
                OnDestroyWithoutIdentity(args, who, plr);
                return;
            }

            short ident;
            using (BinaryReader r = new BinaryReader(new MemoryStream(args.Msg.readBuffer, args.Index, args.Length)))
            {
                ident = r.ReadInt16();
            }

            Projectile proj = null;
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (p.active && p.owner == who && GetIdentity(p) == ident)
                {
                    proj = p;
                    break;
                }
            }

            if (proj == null)
            {
                notFound++;
                return;
            }

            if (!IsSlotEviction(plr.TPlayer, proj)) return;

            args.Handled = true;
            blocked++;
            Resync(who, proj);
        }

        // Cadangan kalau "identity" tidak ditemukan: tidak tahu persis proyektil mana yang dihapus,
        // jadi saat pemain memegang item summon, penghapusan dibatalkan dan semua summon miliknya dikirim ulang.
        private void OnDestroyWithoutIdentity(GetDataEventArgs args, int who, TSPlayer plr)
        {
            Player pl = plr.TPlayer;
            Item held = pl.HeldItem;
            if (held == null || held.shoot <= 0) { destroyOther++; return; }

            bool sentryMode = UnlimitedSentries && held.sentry;
            bool minionMode = UnlimitedMinions && !held.sentry && held.buffType > 0 && PlayerHasBuff(pl, held.buffType);
            if (!sentryMode && !minionMode) { destroyOther++; return; }

            bool any = false;
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (!p.active || p.owner != who) continue;

                bool match = sentryMode ? (p.sentry && p.timeLeft > SentryExpireTicks)
                                        : (!p.sentry && (p.minion || p.minionSlots > 0f));
                if (!match) continue;

                any = true;
                Resync(who, p);
            }

            if (!any) { destroyOther++; return; }

            args.Handled = true;
            blocked++;
            fallbackBlocked++;
        }

        private void Resync(int who, Projectile proj)
        {
            if (!ResyncToOwner) return;
            NetMessage.SendData((int)PacketTypes.ProjectileNew, who, -1, null, proj.whoAmI);
            resynced++;
        }

        // True kalau penghapusan ini akibat batas slot (bukan buff dibatalkan atau umur sentry habis).
        private bool IsSlotEviction(Player pl, Projectile proj)
        {
            if (proj.sentry)
            {
                if (!UnlimitedSentries) return false;
                if (proj.timeLeft <= SentryExpireTicks) { sentryExpiring++; return false; }
                return true;
            }

            if (proj.minion || proj.minionSlots > 0f)
            {
                if (!UnlimitedMinions) return false;
                Item held = pl.HeldItem;
                bool ok = held != null && held.shoot > 0 && held.buffType > 0 && PlayerHasBuff(pl, held.buffType);
                if (!ok) minionRejected++;
                return ok;
            }

            destroyOther++;
            return false;
        }

        private static bool PlayerHasBuff(Player pl, int buffId)
        {
            for (int i = 0; i < pl.buffType.Length; i++)
            {
                if (pl.buffType[i] == buffId && pl.buffTime[i] > 0) return true;
            }
            return false;
        }
    }
}
