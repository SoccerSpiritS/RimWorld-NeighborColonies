using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace NeighborColonies
{
    /// <summary>Fills the visiting map from <see cref="Source"/>. Unknown defs are skipped, never fatal.</summary>
    public class GenStep_BuildSnapshot : GenStep
    {
        public static Snapshot Source;
        /// <summary>Things and pawns of the last build that could not be recreated.</summary>
        public static int Skipped;

        public override int SeedPart => 748120533;

        public override void Generate(Map map, GenStepParams parms)
        {
            Snapshot s = Source ?? throw new InvalidOperationException("No snapshot to build.");
            Skipped = 0;

            map.regionAndRoomUpdater.Enabled = false;
            try
            {
                BuildTerrain(map, s);
                BuildRocks(map, s);
                var things = s.Things.Where(t => t != null).ToLookup(t => SpawnOrder(Vanilla.Find<ThingDef>(t.Def)));
                foreach (ThingData data in things[0]) Try(data.Def, () => SpawnThing(map, data));
                ForEachDef<RoofDef>(map, s.Roof, (cell, roof) => map.roofGrid.SetRoof(cell, roof));
                // Beds and pawns ask which room they are in as soon as they spawn.
                map.regionAndRoomUpdater.Enabled = true;
                map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
                for (int order = 1; order <= 3; order++)
                {
                    foreach (ThingData data in things[order]) Try(data.Def, () => SpawnThing(map, data));
                }
                List<PawnData> datas = s.Pawns.Where(p => p != null).ToList();
                var pawns = new List<Pawn>();
                foreach (PawnData data in datas)
                {
                    Pawn pawn = null;
                    Try(data.Nick ?? data.Kind, () => (pawn = PawnBuilder.Spawn(map, data)) != null);
                    pawns.Add(pawn);
                }
                // Relations refer to positions in the original list, where nothing may be missing.
                if (datas.Count == s.Pawns.Count) PawnDetails.Finish(pawns, datas);
            }
            finally
            {
                map.regionAndRoomUpdater.Enabled = true;
            }
        }

        public override void PostMapInitialized(Map map, GenStepParams parms)
        {
            Source.Fog?.ForEach(map.cellIndices.NumGridCells,
                (i, _) => map.fogGrid.Refog(CellRect.SingleCell(map.cellIndices.IndexToCell(i))));
            TurnThingsOn(map);
#if SELFTEST
            if (SelfTest.BreakNextVisit) throw new InvalidOperationException("Deliberate failure for the self-test.");
#endif
        }

        /// <summary>Buildings and stone chunks wipe filth when they spawn, so filth has to come last.</summary>
        private static int SpawnOrder(ThingDef def)
        {
            switch (def?.category)
            {
                case ThingCategory.Building: return def.IsBed ? 1 : 0;
                case ThingCategory.Filth: return 3;
                default: return 2;
            }
        }

        /// <summary>Whether the visitor sees less than the owner. Call it right after building.</summary>
        public static bool IsIncomplete(Snapshot s)
        {
            bool GoneFloor(CellLayer layer) => layer?.Palette != null && layer.Palette.Any(name => Vanilla.Find<TerrainDef>(name) == null);
            return s.Incomplete || Skipped > 0 || GoneFloor(s.Terrain) || GoneFloor(s.UnderTerrain) || GoneFloor(s.Foundation) || PawnDetails.AnyMissing(s.Pawns);
        }

        private static void Try(string what, Func<bool> build)
        {
            try
            {
                if (!build()) Skipped++;
            }
            catch (Exception e)
            {
                Skipped++;
                Log.Warning("[NeighborColonies] Skipped " + what + ": " + e);
            }
        }

        private static void ForEachDef<T>(Map map, CellLayer layer, Action<IntVec3, T> action) where T : Def
        {
            if (layer == null) return;
            T[] defs = layer.Palette.Select(Vanilla.Find<T>).ToArray();
            layer.ForEach(map.cellIndices.NumGridCells, (i, p) =>
            {
                if (defs[p] != null) action(map.cellIndices.IndexToCell(i), defs[p]);
            });
        }

        private static void BuildTerrain(Map map, Snapshot s)
        {
            foreach (IntVec3 cell in map.AllCells) map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil);
            ForEachDef<TerrainDef>(map, s.UnderTerrain, (c, t) => { if (!t.layerable) map.terrainGrid.SetTerrain(c, t); });
            ForEachDef<TerrainDef>(map, s.Terrain, (c, t) => map.terrainGrid.SetTerrain(c, t));
            ForEachDef<TerrainDef>(map, s.Foundation, (c, t) =>
            {
                int i = map.cellIndices.CellToIndex(c);
                if (!t.isFoundation) return;
                // SetFoundation refuses cells that already have a floor on top.
                if (map.terrainGrid.UnderTerrainAt(i) == null) map.terrainGrid.SetFoundation(c, t);
                else map.terrainGrid.foundationGrid[i] = t;
            });
            ForEachDef<ColorDef>(map, s.TerrainColor, (c, color) => map.terrainGrid.colorGrid[map.cellIndices.CellToIndex(c)] = color);
        }

        private static void BuildRocks(Map map, Snapshot s)
        {
            ForEachDef<ThingDef>(map, s.Rock, (cell, def) =>
            {
                if (def.category == ThingCategory.Building && def.Size == IntVec2.One && !def.MadeFromStuff)
                    GenSpawn.Spawn(def, cell, map);
            });
        }

        private static bool SpawnThing(Map map, ThingData data)
        {
            Thing thing = Make(data);
            if (thing == null) return false;
            var cell = new IntVec3(data.X, 0, data.Z);
            if (!cell.InBounds(map)) return false;

            if (data.Minified)
            {
                thing = thing.MakeMinified();
                if (thing == null) return false;
            }
            else if (thing is Filth filth)
            {
                filth.thickness = Math.Max(1, Math.Min(5, data.Count));
            }
            return GenSpawn.Spawn(thing, cell, map, new Rot4(data.Rot & 3)) != null;
        }

        public static Thing Make(ThingData data)
        {
            ThingDef def = Vanilla.Find<ThingDef>(data?.Def);
            if (def == null || typeof(Building_VoidMonolith).IsAssignableFrom(def.thingClass)) return null;
            if (def.category != ThingCategory.Building && def.category != ThingCategory.Item
                && def.category != ThingCategory.Plant && def.category != ThingCategory.Filth) return null;

            Thing thing = ThingMaker.MakeThing(def, Vanilla.Stuff(def, Vanilla.Find<ThingDef>(data.Stuff)));
            if (def.category == ThingCategory.Item) thing.stackCount = Math.Max(1, Math.Min(def.stackLimit, data.Count));
            if (data.Quality.HasValue)
            {
                thing.TryGetComp<CompQuality>()?.SetQuality((QualityCategory)Math.Max(0, Math.Min(6, data.Quality.Value)), null);
            }
            ThingStyleDef style = Vanilla.Find<ThingStyleDef>(data.Style);
            if (style != null) thing.SetStyleDef(style);
            var color = Vanilla.Unpack(data.Color);
            if (color.HasValue) thing.TryGetComp<CompColorable>()?.SetColor(color.Value);
            ColorDef paint = Vanilla.Find<ColorDef>(data.Paint);
            if (paint != null && thing is Building building) building.ChangePaint(paint);
            if (thing is Plant plant && data.Growth.HasValue) plant.Growth = data.Growth.Value;
            return thing;
        }

        /// <summary>Things here are never ticked, so power and fuel are set by hand for lamps and fires to look lit.</summary>
        private static void TurnThingsOn(Map map)
        {
            List<Thing> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).ToList();
            foreach (Thing thing in buildings)
            {
                try
                {
                    CompRefuelable fuel = thing.TryGetComp<CompRefuelable>();
                    if (fuel != null && !fuel.HasFuel) fuel.Refuel(fuel.Props.fuelCapacity);
                    CompPowerTrader power = thing.TryGetComp<CompPowerTrader>();
                    if (power != null)
                    {
                        if (FlickUtility.WantsToBeOn(thing)) power.PowerOn = true;
                        // Generators don't run here. With no demand the power net leaves everything on.
                        power.PowerOutput = 0f;
                    }
                }
                catch (Exception e)
                {
                    Log.Warning("[NeighborColonies] Could not turn on " + thing.def.defName + ": " + e.Message);
                }
            }
        }
    }
}
