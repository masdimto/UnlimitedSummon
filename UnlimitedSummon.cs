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
        public override Version Version => new Version(3, 3, 0);
        public override string Description => "Satu kali summon memunculkan beberapa sentry/minion sesuai /sentrycap dan /minioncap.";

        // ===== PENGATURAN =====
        private const int DefaultCap = 1;          // nilai awal tiap pemain (1 = summon normal)
        private const int ReserveSlots = 200;      // slot proyektil yang selalu disisakan (senjata, peluru, boss) supaya tidak macet
        private const int UseGraceTicks = 12;      // summon dianggap baru dipasang kalau pemain memakai item summon dalam rentang ini
        private const int CooldownTicks = 20;      // jeda minimal antar penggandaan per pemain (mencegah salinan digandakan lagi)
        private const float SentrySpacing = 28f;   // jarak antar sentry kembar (piksel, ke kiri/kanan)
        private const float MinionSpacing = 10f;   // jarak antar minion kembar

        // Kalau Terraria versi ini punya anggota "identity", salinan diberi identitas unik (mengikuti SentrySynergy)
        private static readonly FieldInfo IdentityField = typeof(Projectile).GetField("identity");

        private readonly int[] sentryCap = new int[Main.maxPlayers];
        private readonly int[] minionCap = new int[Main.maxPlayers];
        private readonly int[] lastClone = new int[Main.maxPlayers];
        private readonly int[] lastUse = new int[Main.maxPlayers];
        private readonly bool[] seen = new bool[Main.maxProjectiles];
        private readonly bool[] ours = new bool[Main.maxProjectiles];
        private bool initialized;
        private int tick;

        private int copiesSpawned, noSlot, summonsCloned, skippedNotUsing, skippedCooldown;

        public UnlimitedSummons(Main game) : base(game)
        {
            for (int i = 0; i < sentryCap.Length; i++) { sentryCap[i] = DefaultCap; minionCap[i] = DefaultCap; }
        }

        public override void Initialize()
        {
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
            ServerApi.Hooks.ServerLeave.Register(this, OnLeave);
            Commands.ChatCommands.Add(new Command(OnSentryCap, "sentrycap"));
            Commands.ChatCommands.Add(new Command(OnMinionCap, "minioncap"));
            Console.WriteLine("[UnlimitedSummons] v" + Version + " loaded");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
                ServerApi.Hooks.ServerLeave.Deregister(this, OnLeave);
                Commands.ChatCommands.RemoveAll(c => c.CommandDelegate == OnSentryCap || c.CommandDelegate == OnMinionCap);
            }
            base.Dispose(disposing);
        }

        private void OnLeave(LeaveEventArgs args)
        {
            if (args.Who >= 0 && args.Who < sentryCap.Length) { sentryCap[args.Who] = DefaultCap; minionCap[args.Who] = DefaultCap; }
        }

        private void OnSentryCap(CommandArgs e) { HandleCap(e, true); }
        private void OnMinionCap(CommandArgs e) { HandleCap(e, false); }

        // /sentrycap <jumlah>      -> sekali pasang sentry muncul <jumlah> buah (tanpa batas atas)
        // /sentrycap               -> lihat nilai sekarang + angka debug
        // /sentrycap clear         -> hapus salinan sentry buatan plugin milikmu
        // /sentrycap clear all     -> hapus SEMUA sentry milikmu (termasuk yang asli)
        // (minion: sama, pakai /minioncap)
        private void HandleCap(CommandArgs e, bool sentry)
        {
            int me = e.Player.Index;
            string cmd = sentry ? "/sentrycap" : "/minioncap";
            string label = sentry ? "sentry" : "minion";
            int[] cap = sentry ? sentryCap : minionCap;

            if (e.Parameters.Count == 0)
            {
                int active = 0, copies = 0, total = 0;
                for (int s = 0; s < Main.maxProjectiles; s++)
                {
                    Projectile p = Main.projectile[s];
                    if (!p.active) continue;
                    active++;
                    if (p.owner != me || !IsSummon(p) || p.sentry != sentry) continue;
                    total++;
                    if (ours[s]) copies++;
                }

                e.Player.SendInfoMessage("[UnlimitedSummons] " + cmd + " kamu: " + cap[me] + ". Pakai: " + cmd + " <jumlah>, " + cmd + " clear");
                e.Player.SendInfoMessage(label + " aktif milikmu: " + total + " (salinan plugin: " + copies + "), slot proyektil terpakai: "
                    + active + "/" + Main.maxProjectiles + " (disisakan " + ReserveSlots + ")");
                e.Player.SendInfoMessage("Digandakan: " + summonsCloned + ", salinan dibuat: " + copiesSpawned + ", slot penuh: " + noSlot
                    + ", dilewati (tidak sedang memakai item): " + skippedNotUsing + ", dilewati (jeda): " + skippedCooldown);
                return;
            }

            if (e.Parameters[0].ToLowerInvariant() == "clear")
            {
                bool all = e.Parameters.Count >= 2 && e.Parameters[1].ToLowerInvariant() == "all";
                int removed = 0;
                for (int s = 0; s < Main.maxProjectiles; s++)
                {
                    Projectile p = Main.projectile[s];
                    if (!p.active || p.owner != me || !IsSummon(p) || p.sentry != sentry) continue;
                    if (!all && !ours[s]) continue;
                    p.Kill();
                    ours[s] = false;
                    removed++;
                }
                e.Player.SendSuccessMessage((all ? "Semua " : "Salinan ") + label + " milikmu dihapus: " + removed);
                return;
            }

            int n;
            if (!int.TryParse(e.Parameters[0], out n) || n < 1)
            {
                e.Player.SendErrorMessage("Jumlah harus angka 1 atau lebih. Contoh: " + cmd + " 5");
                return;
            }

            cap[me] = n;
            e.Player.SendSuccessMessage(cmd + " diatur ke " + n + ". Sekali pasang " + label + " akan muncul " + n + " buah.");
        }

        private static bool IsSummon(Projectile p)
        {
            return p.sentry || p.minion || p.minionSlots > 0f;
        }

        // Pemain sedang memakai item summon (animasi item ATAU tombol pakai ditekan)
        private static bool IsUsingSummonItem(Player pl)
        {
            if (pl == null || !pl.active) return false;
            if (pl.itemAnimation <= 0 && !pl.controlUseItem) return false;
            Item held = pl.HeldItem;
            return held != null && held.shoot > 0 && (held.sentry || held.buffType > 0);
        }

        private void OnGameUpdate(EventArgs args)
        {
            tick++;

            for (int pi = 0; pi < Main.maxPlayers; pi++)
            {
                if (IsUsingSummonItem(Main.player[pi])) lastUse[pi] = tick;
            }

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

                int extra = (proj.sentry ? sentryCap[owner] : minionCap[owner]) - 1;
                if (extra <= 0) continue;

                if (tick - lastUse[owner] > UseGraceTicks) { skippedNotUsing++; continue; }
                if (tick - lastClone[owner] < CooldownTicks) { skippedCooldown++; continue; }

                lastClone[owner] = tick;
                summonsCloned++;
                SpawnCopies(proj, extra);
            }
        }

        private void SpawnCopies(Projectile src, int extra)
        {
            float spacing = src.sentry ? SentrySpacing : MinionSpacing;

            int free = 0;
            for (int j = 0; j < Main.maxProjectiles; j++)
            {
                if (!Main.projectile[j].active) free++;
            }

            for (int k = 1; k <= extra; k++)
            {
                if (free <= ReserveSlots) { noSlot++; return; }

                int target = -1;
                for (int j = 0; j < Main.maxProjectiles; j++)
                {
                    if (!Main.projectile[j].active) { target = j; break; }
                }
                if (target < 0) { noSlot++; return; }
                free--;

                // Kiri, kanan, kiri jauh, kanan jauh, dst.
                int step = (k + 1) / 2;
                float dx = (k % 2 == 1 ? -1f : 1f) * spacing * step;

                Projectile np = Main.projectile[target];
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
                    IdentityField.SetValue(np, Convert.ChangeType(30000 + target, IdentityField.FieldType));

                ours[target] = true;
                seen[target] = true;
                copiesSpawned++;

                NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, target);
            }
        }
    }
}
