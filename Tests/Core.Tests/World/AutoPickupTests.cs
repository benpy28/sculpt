using System;
using NUnit.Framework;
using Sculpt.Core.Net;

namespace Sculpt.Core.Tests.World
{
    /// <summary>
    /// Heals are picked up by walking over them (Ben 2026-11-29: "auto-pick up heals like a medkit when walking over them
    /// even if already holding one"): they top up the stack you carry or fill a free slot, never swap anything out, and
    /// never take what you dropped yourself.
    /// </summary>
    public class AutoPickupTests
    {
        private static SubGrid Flat()
        {
            var g = new SubGrid(8, 4, 8, -16);
            g.FillBaseGround();
            g.ClearChanges();
            return g;
        }

        private sealed class Brain : IBotBrain
        {
            public Func<NetServer, ServerPlayer, InputCmd> F;
            public bool CountsAsPlayer => true;
            public InputCmd Next(NetServer s, ServerPlayer me) => InputCmd.Quantize(F(s, me));
        }

        /// <summary>A server with one player who walks forward (+Z) at run speed when <paramref name="walk"/> says so.</summary>
        private static (NetServer s, ServerPlayer p) Setup(Bag bag, Func<int, bool> walk, int slot = 0)
        {
            var s = new NetServer(Flat(), new MovementConfig(), new NetConfig(), (c, d, r) => { });
            var p = s.AddBot(new Brain { F = (sv, me) => new InputCmd { Tick = sv.Tick, ViewTick = sv.Tick, Move = new MoveInput { MoveZ = walk(sv.Tick) ? 1 : 0 } } },
                1, new Vec3d(12, 0, 8), 0);
            for (int i = 0; i < 30 * SimTime.Per60; i++) s.Step();
            p.State.Hand.Bag = bag;
            p.State.Hand.Slot = (byte)slot;
            p.State.Hand.PrevSlot = (byte)slot;
            return (s, p);
        }

        private static int Put(NetServer s, Item kind, int count, Vec3d at, int droppedBy = 0) =>
            s.Items.Add(new GroundItem { Kind = kind, Count = count, Position = at, DroppedBy = droppedBy, DroppedTick = int.MinValue / 2 });

        private static void Run(NetServer s, double seconds)
        {
            for (int i = 0; i < seconds * SimTime.TicksPerSecond; i++) s.Step();
        }

        [Test]
        public void WalkingOverAMedkit_WhileHoldingOne_TopsUpTheStack_WithNoPress()
        {
            var bag = new Bag { S0 = Item.Pump, S1 = Item.Ar, S4 = Item.Medkit, N4 = 1 };
            var (s, p) = Setup(bag, t => true);
            Vec3d ahead = p.State.Position + new Vec3d(0, 0, 3);
            int id = Put(s, Item.Medkit, 1, ahead);
            Run(s, 1.0);
            Assert.That(s.Items.IndexOf(id), Is.EqualTo(-1), "walked over and picked up");
            Assert.That(p.State.Hand.Bag[4], Is.EqualTo(Item.Medkit));
            Assert.That(p.State.Hand.Bag.CountIn(4), Is.EqualTo(2), "joined the kit already carried");
            Assert.That(p.State.Hand.Slot, Is.EqualTo(0), "the held gun stays in hand");
        }

        [Test]
        public void APartStackTakesOnlyWhatFits_TheRestStaysOnTheGround()
        {
            var bag = new Bag { S0 = Item.Pump, S4 = Item.Bandage, N4 = 5 };
            var (s, p) = Setup(bag, t => false);
            int id = Put(s, Item.Bandage, 3, p.State.Position + new Vec3d(0.3, 0, 0));
            Run(s, 0.2);
            Assert.That(p.State.Hand.Bag.CountIn(4), Is.EqualTo(6), "filled to the carry limit");
            Assert.That(s.Items.TryGet(id, out GroundItem left) ? left.Count : 0, Is.EqualTo(2), "the rest is still there");
            Run(s, 1.0);
            Assert.That(s.Items.TryGet(id, out left) ? left.Count : 0, Is.EqualTo(2), "a full stack takes no more, standing on it changes nothing");
        }

        [Test]
        public void ANewKindOfHeal_GoesIntoAFreeSlot_ButAFullBagNeverSwaps()
        {
            var (s, p) = Setup(new Bag { S0 = Item.Pump, S1 = Item.Ar }, t => false);
            int id = Put(s, Item.Bandage, 2, p.State.Position + new Vec3d(0, 0, 0.4));
            Run(s, 0.2);
            Assert.That(s.Items.IndexOf(id), Is.EqualTo(-1));
            Assert.That(p.State.Hand.Bag.SlotOf(Item.Bandage), Is.EqualTo(4), "the heals slot (default prefs)");
            Assert.That(p.State.Hand.Bag.Count(4), Is.EqualTo(2));

            var full = new Bag { S0 = Item.Pump, S1 = Item.Ar, S2 = Item.Smg, S3 = Item.Pistol, S4 = Item.Grenade, N4 = 2 };
            var (s2, p2) = Setup(full, t => false);
            int kit = Put(s2, Item.Medkit, 1, p2.State.Position + new Vec3d(0, 0, 0.4));
            Run(s2, 1.0);
            Assert.That(s2.Items.IndexOf(kit), Is.GreaterThanOrEqualTo(0), "a full bag never swaps something out by walking");
            Assert.That(p2.State.Hand.Bag[0], Is.EqualTo(Item.Pump));
            Assert.That(p2.State.Hand.Bag[4], Is.EqualTo(Item.Grenade));
        }

        [Test]
        public void OnlyHeals_OnlyWithinReach_AndNeverYourOwnDrop()
        {
            var (s, p) = Setup(new Bag { S0 = Item.Pump }, t => false);
            Vec3d at = p.State.Position;
            int gun = Put(s, Item.Ar, 1, at + new Vec3d(0, 0, 0.3));
            int nades = Put(s, Item.Grenade, 2, at + new Vec3d(0.3, 0, 0));
            int far = Put(s, Item.Medkit, 1, at + new Vec3d(0, 0, 1.4));
            int mine = Put(s, Item.Bandage, 2, at + new Vec3d(-0.3, 0, 0), droppedBy: p.Id);
            int above = Put(s, Item.Bandage, 2, at + new Vec3d(0.2, 2.5, 0));
            Run(s, 1.0);
            foreach (int id in new[] { gun, nades, far, mine, above })
                Assert.That(s.Items.IndexOf(id), Is.GreaterThanOrEqualTo(0), $"item {id} stays (guns, grenades, out of reach, own drop, a floor up)");
            Assert.That(p.State.Hand.Bag[4], Is.EqualTo(Item.None));
        }

        [Test]
        public void DroppingYourHeals_AndStandingOnThem_DoesNotPickThemBackUp()
        {
            var bag = new Bag { S0 = Item.Pump, S4 = Item.Medkit, N4 = 2 };
            var (s, p) = Setup(bag, t => false, slot: 4);
            p.State.Hand.Mode = HandMode.Weapon;
            s.Movement.Items.AutoPickupReach = 1.2; // the drop lands 0.9 m ahead: make sure it is within reach
            Assert.That(ItemRules.TryDrop(ref p.State, s.Items, s.Grid, 0, p.Id, s.Tick, s.Movement), Is.True);
            Run(s, 2.0);
            Assert.That(p.State.Hand.Bag.SlotOf(Item.Medkit), Is.EqualTo(-1), "your own drop stays on the ground");
        }

        [Test]
        public void TheSwitchTurnsItOff()
        {
            var (s, p) = Setup(new Bag { S0 = Item.Pump }, t => false);
            s.Movement.Items.AutoPickupHeals = false;
            int id = Put(s, Item.Bandage, 2, p.State.Position + new Vec3d(0, 0, 0.3));
            Run(s, 1.0);
            Assert.That(s.Items.IndexOf(id), Is.GreaterThanOrEqualTo(0), "switch off: nothing picked up");
        }

        [Test]
        public void AWallBetween_StopsIt()
        {
            var g = Flat();
            // A one sub-cell thick wall right next to the player, the bandage on the far side within reach.
            var s = new NetServer(g, new MovementConfig(), new NetConfig(), (c, d, r) => { });
            var p = s.AddBot(new Brain { F = (sv, me) => new InputCmd { Tick = sv.Tick, ViewTick = sv.Tick } }, 1, new Vec3d(12, 0, 8), 0);
            for (int i = 0; i < 30 * SimTime.Per60; i++) s.Step();
            p.State.Hand.Bag = new Bag { S0 = Item.Pump };
            Vec3d at = p.State.Position;
            s.Movement.Items.AutoPickupReach = 1.0;
            int wz = (int)Math.Floor((at.Z + 0.7) / SubGrid.SubSize);
            int x0 = (int)Math.Floor((at.X - 2) / SubGrid.SubSize), x1 = (int)Math.Floor((at.X + 2) / SubGrid.SubSize);
            for (int x = x0; x <= x1; x++)
                for (int y = 0; y < 10; y++) g.Set(x, y, wz, 1);
            int id = Put(s, Item.Bandage, 2, new Vec3d(at.X, at.Y, (wz + 1) * SubGrid.SubSize + 0.05));
            Run(s, 1.0);
            Assert.That(s.Items.IndexOf(id), Is.GreaterThanOrEqualTo(0), "no picking up through a wall");
        }
    }
}
