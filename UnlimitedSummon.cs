using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerrariaApi.Server;
using TShockAPI;

namespace UnlimitedSummonsPlugin
{
    [ApiVersion(2, 1)]
    public class UnlimitedSummons : TerrariaPlugin
    {
        public override string Name => "UnlimitedSummons";
        public override string Author => "Custom";
        public override Version Version => new Version(3, 0, 0);
        public override string Description => "Satu kali summon memunculkan beberapa sentry/minion sesuai /summoncap <jumlah>.";

        // ===== PENGATURAN =====
        private const int DefaultCap = 1;          // nilai awal tiap pemain (1 = summon normal)
        private const int MaxCap = 10;             // batas /summoncap supaya server tidak lag
        private const float SentrySpacing = 28f;   // jarak antar sentry kembar (piksel, ke kiri/kanan)
        private const float MinionSpacing = 10f;   // jarak antar minion kembar

        // Kalau Terraria versi ini punya anggota "identity", salinan diberi identitas unik (mengikuti SentrySynergy)
        private static readonly FieldInfo IdentityField = typeof(Projectile).GetField("identity");

        private readonly int[] cap = new int[Main.maxPlayers];
        private readonly bool[] seen = new bool[Main.maxProjectiles];
        private readonly bool[] ours = new bool[Main.maxProjectiles];
        private bool initialized;

        private int copiesSpawned, noSlot, summonsDetected;

        public UnlimitedSummons(Main game) : base(game)
        {
            for (int i = 0; i < cap.Length; i++) cap[i] = DefaultCap;
        }

        public override void Initialize()
        {
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
            ServerApi.Hooks.ServerLeave.Register(this, OnLeave);
            Commands.ChatCommands.Add(new Command(OnSummonCap, "summoncap"));
            Console.WriteLine("[UnlimitedSummons] v" + Version + " loaded");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
                ServerApi.Hooks.ServerLeave.Deregister(this, OnLeave);
                Commands.ChatCommands.RemoveAll(c => c.CommandDelegate == OnSummonCap);
            }
            base.Dispose(disposing);
        }

        private void OnLeave(LeaveEventArgs args)
        {
            if (args.Who >= 0 && args.Who < cap.Length) cap[args.Who] = DefaultCap;
        }

        // /summoncap <jumlah>  -> sekali summon memunculkan <jumlah> sentry/minion
        // /summoncap           -> lihat nilai sekarang
        private void OnSummonCap(CommandArgs e)
        {
            int i = e.Player.Index;

            if (e.Parameters.Count == 0)
            {
                e.Player.SendInfoMessage("[UnlimitedSummons] SummonCap kamu: " + cap[i] + " (maks " + MaxCap + "). Pakai: /summoncap <1-" + MaxCap + ">");
                e.Player.SendInfoMessage("Summon terdeteksi: " + summonsDetected + ", salinan dibuat: " + copiesSpawned + ", slot penuh: " + noSlot);
                return;
            }

            int n;
            if (!int.TryParse(e.Parameters[0], out n) || n < 1 || n > MaxCap)
            {
                e.Player.SendErrorMessage("Jumlah harus angka 1 sampai " + MaxCap + ". Contoh: /summoncap 5");
                return;
            }

            cap[i] = n;
            e.Player.SendSuccessMessage("SummonCap diatur ke " + n + ". Sekali summon sentry/minion akan muncul " + n + " buah.");
        }

        private static bool IsSummon(Projectile p)
        {
            return p.sentry || p.minion || p.minionSlots > 0f;
        }

        private void OnGameUpdate(EventArgs args)
        {
            // Proyektil yang sudah ada saat plugin menyala tidak dihitung sebagai summon baru
            if (!initialized)
            {
                for (int s = 0; s < Main.maxProjectiles; s++) seen[s] = Main.projectile[s].active;
                initialized = true;
                return;
            }

            for (int slot = 0; slot < Main.maxProjectiles; slot++)
            {
                Projectile proj = Main.projectile[slot];

                if (!proj.active)
                {
                    seen[slot] = false;
                    ours[slot] = false;
                    continue;
                }

                if (seen[slot]) continue;
                seen[slot] = true;

                if (ours[slot] || !IsSummon(proj)) continue;

                int owner = proj.owner;
                if (owner < 0 || owner >= Main.maxPlayers) continue;

                int extra = cap[owner] - 1;
                if (extra <= 0) continue;

                summonsDetected++;
                SpawnCopies(proj, extra);
            }
        }

        private void SpawnCopies(Projectile src, int extra)
        {
            float spacing = src.sentry ? SentrySpacing : MinionSpacing;

            for (int k = 1; k <= extra; k++)
            {
                int free = -1;
                for (int j = 0; j < Main.maxProjectiles; j++)
                {
                    if (!Main.projectile[j].active) { free = j; break; }
                }
                if (free < 0) { noSlot++; return; }

                // Kiri, kanan, kiri jauh, kanan jauh, dst.
                int step = (k + 1) / 2;
                float dx = (k % 2 == 1 ? -1f : 1f) * spacing * step;

                Projectile np = Main.projectile[free];
                np.SetDefaults(src.type);
                np.position = src.position + new Vector2(dx, 0f);
                np.velocity = src.velocity;
                np.damage = src.damage;
                np.knockBack = src.knockBack;
                np.owner = src.owner;
                np.ai[0] = src.ai[0];
                np.ai[1] = src.ai[1];
                np.timeLeft = src.timeLeft;
                np.active = true;

                if (IdentityField != null)
                    IdentityField.SetValue(np, Convert.ChangeType(30000 + free, IdentityField.FieldType));

                ours[free] = true;
                seen[free] = true;
                copiesSpawned++;

                NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, free);
            }
        }
    }
}
