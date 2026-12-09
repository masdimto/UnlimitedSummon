using System;
using System.IO;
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
        public override Version Version => new Version(1, 1, 0);
        public override string Description => "Minion dan sentry tanpa batas slot (batas slot dibatalkan di server).";

        // ===== PENGATURAN =====
        private static readonly bool UnlimitedMinions = true;     // minion tanpa batas
        private static readonly bool UnlimitedSentries = true;    // sentry tanpa batas
        private const int SentryExpireTicks = 60;       // sentry yang sisa umurnya <= ini dianggap habis alami (boleh hilang)
        private static readonly bool ResyncToOwner = true;        // kirim ulang proyektil ke pemilik supaya hidup lagi di layarnya

        // Identity proyektil (id yang dikirim client saat menghapus proyektil)
        private static readonly System.Reflection.FieldInfo IdentityField = typeof(Projectile).GetField("identity");

        private int blocked, resynced, notFound, destroyTotal, destroyOther, sentryExpiring, minionRejected;

        public UnlimitedSummons(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.NetGetData.Register(this, OnGetData);
            Commands.ChatCommands.Add(new Command(OnDebug, "unlimiteddebug"));
            Console.WriteLine("[UnlimitedSummons] v" + Version + " loaded");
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

        private void OnDebug(CommandArgs e)
        {
            int minions = 0, sentries = 0;
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (!p.active || p.owner != e.Player.Index) continue;
                if (p.sentry) sentries++;
                else if (p.minion || p.minionSlots > 0f) minions++;
            }

            e.Player.SendInfoMessage("[UnlimitedSummons] minion aktif: " + minions + ", sentry aktif: " + sentries);
            e.Player.SendInfoMessage("Penghapusan dibatalkan: " + blocked + ", dikirim ulang ke pemilik: " + resynced
                + ", proyektil tidak ditemukan: " + notFound);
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

            short ident;
            using (BinaryReader r = new BinaryReader(new MemoryStream(args.Msg.readBuffer, args.Index, args.Length)))
            {
                ident = r.ReadInt16();
            }
            destroyTotal++;

            Projectile proj = null;
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (p.active && p.owner == who && (int)IdentityField.GetValue(p) == ident)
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

            if (ResyncToOwner)
            {
                NetMessage.SendData((int)PacketTypes.ProjectileNew, who, -1, null, proj.whoAmI);
                resynced++;
            }
        }

        // True kalau penghapusan ini akibat batas slot (bukan buff dibatalkan atau umur sentry habis).
        private bool IsSlotEviction(Player pl, Projectile proj)
        {
            if (proj.sentry)
            {
                if (!UnlimitedSentries) return false;
                if (proj.timeLeft <= SentryExpireTicks) { sentryExpiring++; return false; }
                return true; // sentry tidak pernah dihapus pemain secara manual, jadi tidak perlu cek item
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
