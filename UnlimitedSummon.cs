using System;
using System.Collections.Generic;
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
        public override Version Version => new Version(2, 1, 0);
        public override string Description => "Minion dan sentry tanpa batas slot (batas slot dibatalkan di server).";

        // ===== PENGATURAN =====
        private static readonly bool UnlimitedMinions = true;     // minion tanpa batas
        private static readonly bool UnlimitedSentries = true;    // sentry tanpa batas
        private const int SentryExpireTicks = 60;                 // sentry yang sisa umurnya <= ini dianggap habis alami
        private static readonly bool ResyncToOwner = true;        // kirim ulang proyektil ke pemilik supaya hidup lagi di layarnya
        private const int PendingTimeoutTicks = 2;                // batas waktu mencocokkan summon baru dengan slot proyektilnya

        // Nama "identity" tidak tersedia di versi Terraria ini, jadi pasangan (id dari client -> slot server)
        // dicatat sendiri dari paket ProjectileNew milik summon.
        private class PendingNew
        {
            public int Who;
            public short Ident;
            public int Type;
            public int DieTick;
        }

        private int tick;
        private readonly List<PendingNew> pending = new List<PendingNew>();
        private readonly List<int> candidates = new List<int>();
        private readonly Dictionary<int, int> keyToSlot = new Dictionary<int, int>();
        private readonly int[] slotKey = new int[Main.maxProjectiles];   // 0 = belum dicatat, selain itu key + 1

        private int blocked, resynced, untracked, destroyTotal, sentryExpiring, minionRejected, tracked, newSeen;

        public UnlimitedSummons(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.NetGetData.Register(this, OnGetData);
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
            Commands.ChatCommands.Add(new Command(OnDebug, "unlimiteddebug"));
            Console.WriteLine("[UnlimitedSummons] v" + Version + " loaded");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.NetGetData.Deregister(this, OnGetData);
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
                Commands.ChatCommands.RemoveAll(c => c.CommandDelegate == OnDebug);
            }
            base.Dispose(disposing);
        }

        private static int MakeKey(int who, short ident)
        {
            return (who << 16) | (ushort)ident;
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

            e.Player.SendInfoMessage("[UnlimitedSummons] minion aktif: " + minions + ", sentry aktif: " + sentries
                + ", summon tercatat: " + tracked + " (paket baru dilihat: " + newSeen + ")");
            e.Player.SendInfoMessage("Penghapusan dibatalkan: " + blocked + ", dikirim ulang: " + resynced
                + ", paket hapus: " + destroyTotal + ", bukan summon tercatat: " + untracked
                + ", sentry habis umur: " + sentryExpiring + ", minion ditolak: " + minionRejected);
        }

        private void OnGameUpdate(EventArgs args)
        {
            tick++;

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                if (!Main.projectile[i].active) slotKey[i] = 0;
            }

            if (pending.Count == 0) return;

            // Kumpulkan sentry/minion yang belum tercatat (satu kali scan per tick)
            candidates.Clear();
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (!p.active || slotKey[i] != 0) continue;
                if (p.sentry || p.minion || p.minionSlots > 0f) candidates.Add(i);
            }

            // Cocokkan paket proyektil baru dengan slotnya di server
            for (int k = pending.Count - 1; k >= 0; k--)
            {
                PendingNew pn = pending[k];
                bool done = false;

                for (int c = 0; c < candidates.Count; c++)
                {
                    int i = candidates[c];
                    Projectile p = Main.projectile[i];
                    if (p.owner != pn.Who || p.type != pn.Type) continue;

                    int key = MakeKey(pn.Who, pn.Ident);
                    slotKey[i] = key + 1;
                    keyToSlot[key] = i;
                    candidates.RemoveAt(c);
                    tracked++;
                    done = true;
                    break;
                }

                // Proyektil biasa tidak akan pernah cocok, jadi cukup dibuang setelah 1 tick
                if (done || tick > pn.DieTick) pending.RemoveAt(k);
            }
        }

        private void OnGetData(GetDataEventArgs args)
        {
            if (args.Handled) return;

            if (args.MsgID == PacketTypes.ProjectileNew) { OnProjectileNew(args); return; }
            if (args.MsgID == PacketTypes.ProjectileDestroy) { OnProjectileDestroy(args); }
        }

        // Catat id proyektil baru dari client; hanya yang ternyata sentry/minion yang dipasangkan ke slot (lihat OnGameUpdate)
        private void OnProjectileNew(GetDataEventArgs args)
        {
            int who = args.Msg.whoAmI;
            if (who < 0 || who >= Main.maxPlayers) return;
            if (pending.Count >= 200) return;

            short ident;
            short type;
            using (BinaryReader r = new BinaryReader(new MemoryStream(args.Msg.readBuffer, args.Index, args.Length)))
            {
                ident = r.ReadInt16();
                r.ReadSingle(); r.ReadSingle();   // posisi
                r.ReadSingle(); r.ReadSingle();   // kecepatan
                r.ReadByte();                     // owner
                type = r.ReadInt16();
            }

            newSeen++;
            pending.Add(new PendingNew { Who = who, Ident = ident, Type = type, DieTick = tick + PendingTimeoutTicks });
        }

        // Saat summon baru melebihi slot, CLIENT menghapus summon paling lama lalu mengirim paket
        // "ProjectileDestroy". Paket itu dibatalkan di sini, jadi summon lama tetap hidup di server.
        private void OnProjectileDestroy(GetDataEventArgs args)
        {
            int who = args.Msg.whoAmI;
            if (who < 0 || who >= Main.maxPlayers) return;

            TSPlayer plr = TShock.Players[who];
            if (plr == null || !plr.Active) return;

            destroyTotal++;

            short ident;
            using (BinaryReader r = new BinaryReader(new MemoryStream(args.Msg.readBuffer, args.Index, args.Length)))
            {
                ident = r.ReadInt16();
            }

            int key = MakeKey(who, ident);
            int slot;
            if (!keyToSlot.TryGetValue(key, out slot) || slotKey[slot] != key + 1)
            {
                untracked++; // proyektil biasa (peluru dll.), dibiarkan lewat
                return;
            }

            Projectile proj = Main.projectile[slot];
            if (!proj.active || proj.owner != who) { untracked++; return; }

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
