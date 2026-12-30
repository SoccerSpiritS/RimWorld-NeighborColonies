using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace NeighborColonies
{
    /// <summary>
    /// Makes the visited colony's pawns stroll around. Everything on the map is taken off the game's tick lists,
    /// so nobody gets hungry, works or fights and nothing burns or rots. Only walking and doors are ticked here.
    /// </summary>
    public class StrollComponent : CustomMapComponent
    {
        private class Walker
        {
            public Pawn Pawn;
            public IntVec3 Home;
            public int NextMoveTick;
        }

        private const int Radius = 12;
        private List<Walker> walkers;
        private List<Building_Door> doors;

        public StrollComponent(Map map) : base(map) { }

        public override void MapComponentTick()
        {
            int now = Find.TickManager.TicksGame;
            if (walkers == null) return;

            foreach (Building_Door door in doors)
            {
                if (door.Spawned) door.DoTick();
            }
            for (int i = walkers.Count - 1; i >= 0; i--)
            {
                try
                {
                    Tick(walkers[i], now);
                }
                catch (Exception e)
                {
                    Log.Warning("[NeighborColonies] " + walkers[i].Pawn + " stops strolling: " + e);
                    walkers.RemoveAt(i);
                }
            }
        }

        /// <summary>Has to run before the first tick, or everyone would pick a job in that tick.</summary>
        public void Start()
        {
            int now = Find.TickManager.TicksGame;
            Find.TickManager.RemoveAllFromMap(map);
            doors = map.listerThings.AllThings.OfType<Building_Door>().ToList();
            walkers = map.mapPawns.AllPawnsSpawned
                .Where(p => !p.Downed && p.health.capacities.CapableOf(PawnCapacityDefOf.Moving) && !p.RaceProps.doesntMove && !p.DevelopmentalStage.Baby())
                .Select(p => new Walker { Pawn = p, Home = p.Position, NextMoveTick = now + Rand.Range(0, 300) }).ToList();
        }

        private void Tick(Walker walker, int now)
        {
            Pawn pawn = walker.Pawn;
            if (!pawn.Spawned) return;
            pawn.stances.StanceTrackerTick();
            pawn.rotationTracker.UpdateRotation();
            // Without a job pawns jog. Every other tick makes that a walk.
            if ((now & 1) == 0) pawn.pather.PatherTick();
            if (pawn.pather.Moving)
            {
                walker.NextMoveTick = now + Rand.Range(120, 600);
            }
            else if (now >= walker.NextMoveTick)
            {
                walker.NextMoveTick = now + 120;
                if (TryFindSpot(walker, out IntVec3 spot)) pawn.pather.StartPath(spot, PathEndMode.OnCell);
            }
        }

        private bool TryFindSpot(Walker walker, out IntVec3 spot)
        {
            Pawn pawn = walker.Pawn;
            // People sometimes drop by where someone else was standing, so they don't just circle one spot.
            IntVec3 center = pawn.RaceProps.Humanlike && Rand.Chance(0.35f) ? walkers.RandomElement().Home : walker.Home;
            for (int i = 0; i < 12; i++)
            {
                spot = center + new IntVec3(Rand.RangeInclusive(-Radius, Radius), 0, Rand.RangeInclusive(-Radius, Radius));
                if (spot.InBounds(map) && spot != pawn.Position && spot.Standable(map) && !spot.Fogged(map)
                    && !spot.GetTerrain(map).IsWater && spot.GetDoor(map) == null
                    && pawn.CanReach(spot, PathEndMode.OnCell, Danger.Deadly)) return true;
            }
            spot = IntVec3.Invalid;
            return false;
        }
    }
}