#if SELFTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    /// <summary>-ncload=name opens a save from the test data folder as soon as the game has started.</summary>
    [StaticConstructorOnStartup]
    public static class SelfTestLoader
    {
        static SelfTestLoader()
        {
            if (GenCommandLine.CommandLineArgPassed("ncselftest") && GenCommandLine.TryGetCommandLineArg("savedatafolder", out _)
                && GenCommandLine.TryGetCommandLineArg("ncload", out string save))
                LongEventHandler.QueueLongEvent(() => GameDataSaveLoader.LoadGame(save), null, false, null);
        }
    }

    /// <summary>
    /// Automatic check: save, visit, compare, leave through the menu, save the game, quit.
    /// Build with -p:SelfTest=true and start the game with -ncselftest AND a separate -savedatafolder.
    /// </summary>
    public class SelfTest : GameComponent
    {
        public static bool BreakNextVisit;
        private int step, wait = 120;
        private Snapshot original;
        private string before;
        private bool failed;
        private List<Pawn> visited;
        private List<IntVec3> spots;
        private int startTick;
        private static string Out(string name) => Path.Combine(GenFilePaths.SaveDataFolderPath, name);

        public SelfTest(Game game) { }

        public override void GameComponentUpdate()
        {
            if (step < 0 || Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting) return;
            if (!GenCommandLine.CommandLineArgPassed("ncselftest")
                || !GenCommandLine.TryGetCommandLineArg("savedatafolder", out _)) { step = -1; return; }
            bool serverTest = ServerTest.Wanted();
            if (serverTest && Sharing.Busy) return;
            if (wait-- > 0) return;
            wait = 90;
            try
            {
                if (!serverTest) Run(step++);
                else
                {
                    if (step == 0) File.WriteAllText(Out("nctest.txt"), "");
                    if (!ServerTest.Run(step++, Check, Say)) Finish();
                    else if (ServerTest.Again) step--;
                }
            }
            catch (Exception e) { Check(false, "exception in step " + (step - 1) + ": " + e); Finish(); }
        }

        private void Run(int current)
        {
            switch (current)
            {
                case 0:
                    File.WriteAllText(Out("nctest.txt"), "");
                    Find.TickManager.Pause();
                    CloseDialogs();
                    Map home = Find.Maps.First(m => m.IsPlayerHome);
                    Current.Game.CurrentMap = home;
                    CameraJumper.TryHideWorld();
                    before = State();
                    Say("state before: " + before);
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    string path = Exporter.SaveToFile(home);
                    Say("save ms " + clock.ElapsedMilliseconds + ", bytes " + new FileInfo(path).Length);
                    clock.Restart();
                    original = SnapshotFiles.Read(path);
                    Say("read ms " + clock.ElapsedMilliseconds + ", things " + original.Things.Count + ", pawns " + original.Pawns.Count);
                    ReportFilter(home);
                    Look(original, home);
                    break;
                case 1:
                    ScreenCapture.CaptureScreenshot(Out("shot1-home.png"));
                    break;
                case 2:
                    Snapshot friend = SnapshotFiles.Read(Exporter.SaveToFile(Find.CurrentMap));
                    friend.Id = "friend-1";
                    friend.World = "friend";
                    friend.Faction = "friend\n\n<b>x</b>";
                    friend.Colony = "new {0} home";
                    SnapshotFiles.Write(friend, Path.Combine(SnapshotFiles.Folder, "friend" + SnapshotFiles.Extension));
                    clock = System.Diagnostics.Stopwatch.StartNew();
                    NeighborWorldComponent.Instance.Sync();
                    NeighborWorldComponent.Instance.Sync();
                    var neighbors = Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().ToList();
                    Say("world map ms " + clock.ElapsedMilliseconds + ", neighbors " + neighbors.Count + ", files " + NeighborFiles.All().Count);
                    foreach (NeighborSettlement n in neighbors) Say("   tile " + n.Tile + " " + n.Info.Id);
                    Check(neighbors.Count(n => n.Info.Id == "friend-1") == 1, "the friend is on the world map once");
                    NeighborInfo live = neighbors.First(n => n.Info.Id == "friend-1").Info;
                    foreach (NeighborInfo earlier in NeighborFiles.All().Where(n => n.Kept)) Favorites.Delete(earlier);
                    Check(Favorites.Keep(live) && !Favorites.Keep(live), "a moment is kept once");
                    friend.SavedAt = friend.SavedAt.AddMinutes(5);
                    SnapshotFiles.Write(friend, live.Path);
                    NeighborWorldComponent.Instance.Sync();
                    List<NeighborInfo> listed = NeighborFiles.All();
                    NeighborInfo kept = listed.Single(n => n.Kept);
                    Check(listed[0] == kept && kept.SavedAt == live.SavedAt && listed.First(n => n.Id == "friend-1" && !n.Kept).SavedAt == friend.SavedAt,
                        "a kept colony stays the same after an update and is listed first");
                    Check(NeighborWorldComponent.Instance.OnMap("friend-1").Info.SavedAt == friend.SavedAt
                        && Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().All(n => !n.Info.Kept), "the world map shows only the current version");
                    Check(neighbors.All(n => n.Info.World != original.World), "own colony is not shown as a neighbor");
                    Check(neighbors.All(n => !n.Label.Contains("<")), "no text formatting from names");
                    NeighborSettlement named = neighbors.First(n => n.Info.Id == "friend-1");
                    Check(named.Label == "friend x new {0} home" && Names.With("NC_Visiting", named.Label).EndsWith(named.Label),
                        "names are shown as they are: " + named.Label);
                    Check(neighbors.Select(n => n.Tile).Distinct().Count() == neighbors.Count, "neighbors stand on different tiles");
                    Snapshot otherSave = SnapshotFiles.Read(live.Path);
                    otherSave.Id = "other-save-1";
                    otherSave.World = "otherworld";
                    string otherPath = Path.Combine(SnapshotFiles.Folder, "other" + SnapshotFiles.Extension);
                    SnapshotFiles.Write(otherSave, otherPath);
                    Check(NeighborFiles.All().Any(n => n.Id == "other-save-1"), "a file from someone else is listed");
                    NeighborMod.Settings.RememberWorld("otherworld");
                    Check(NeighborFiles.All().All(n => n.Id != "other-save-1" && n.World != original.World), "exported files of own colonies are not listed, from this save or another");
                    File.Delete(otherPath);
                    Check(!Sharing.Homes().Any(h => { Sharing.StateOf(Exporter.IdOf(h), out bool online); return online; }), "an exported colony does not look uploaded");
                    CheckDistances(5, "by default");
                    var before5 = Tiles();
                    NeighborWorldComponent.Instance.Sync();
                    Check(before5.SetEquals(Tiles()), "nobody moves without a reason");
                    NeighborMod.Settings.MinDistance = 10;
                    clock.Restart();
                    NeighborMod.Instance.WriteSettings();
                    Say("moving ms " + clock.ElapsedMilliseconds);
                    CheckDistances(10, "after changing the setting");
                    NeighborMod.Settings.MinDistance = 5;
                    NeighborMod.Instance.WriteSettings();
                    NeighborSettlement near = NeighborWorldComponent.Instance.OnMap("friend-1");
                    var around = new List<RimWorld.Planet.PlanetTile>();
                    Find.WorldGrid.GetTileNeighbors(near.Tile, around);
                    var second = SettleUtility.AddNewHome(around[0], Faction.OfPlayer);
                    NeighborWorldComponent.Instance.MakeRoom();
                    CheckDistances(5, "after settling next to a neighbor");
                    second.Destroy();
                    neighbors = Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().ToList();
                    NeighborSettlement shown = neighbors.First(n => n.Info.Id == "friend-1");
                    Say("tiles from home to friend " + Find.WorldGrid.TraversalDistanceBetween(Find.CurrentMap.Tile, shown.Tile, true, 200));
                    CameraJumper.TryJumpAndSelect(shown);
                    break;
                case 3:
                    Check(Find.WorldSelector.SelectedObjects.OfType<NeighborSettlement>().Any(n => n.GetGizmos().Any()), "the friend is selected and has a visit button");
                    ScreenCapture.CaptureScreenshot(Out("shot4-world.png"));
                    break;
                case 4:
                    clock = System.Diagnostics.Stopwatch.StartNew();
                    Visit.Begin(original);
                    break;
                case 5:
                    Check(Visit.Active, "visit is active");
                    Compare();
                    Look(original, Visit.Map);
                    visited = Visit.Map.mapPawns.AllPawnsSpawned.ToList();
                    spots = visited.Select(p => p.Position).ToList();
                    // A save can bring its own dialogs, which show up one after the other and pause the game.
                    CloseDialogs();
                    startTick = Find.TickManager.TicksGame;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
                    wait = 540;
                    break;
                case 6:
                    Check(GameDataSaveLoader.SavingIsTemporarilyDisabled, "saving is blocked");
                    Check(Find.TickManager.CurTimeSpeed == TimeSpeed.Normal, "speed is held at normal, ticks passed " + (Find.TickManager.TicksGame - startTick));
                    Check(visited.All(p => p.Spawned), "all pawns are still there");
                    int moved = visited.Where((p, i) => p.Position != spots[i]).Count();
                    Check(moved > 0, "pawns that walked: " + moved + " of " + visited.Count);
                    Check(visited.All(p => p.CurJob == null), "jobs: " + string.Join(", ", visited.Where(p => p.CurJob != null).Select(p => p.def.defName + " " + p.CurJobDef)));
                    var lamps = Visit.Map.listerThings.AllThings.Select(t => t.TryGetComp<CompPowerTrader>()).Where(c => c != null).ToList();
                    Check(lamps.All(c => c.PowerOn || !FlickUtility.WantsToBeOn(c.parent)), "powered things still on, of " + lamps.Count);
                    ScreenCapture.CaptureScreenshot(Out("shot2-visit.png"));
                    break;
                case 7:
                    Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Menu);
                    break;
                case 8:
                    Check(!Visit.Active, "opening the menu ends the visit");
                    Check(RimWorld.Planet.WorldRendererUtility.WorldSelected, "back on the world map, where the visit began");
                    CameraJumper.TryHideWorld();
                    Check(!GameDataSaveLoader.SavingIsTemporarilyDisabled, "saving works again");
                    Check(!visited.Any(p => Find.WorldPawns.Contains(p)), "no visited pawn became a world pawn");
                    string after = State();
                    Check(after == before, "game state unchanged: " + after);
                    Find.MainTabsRoot.EscapeCurrentTab(false);
                    Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("NC_Neighbors"));
                    break;
                case 9:
                    ScreenCapture.CaptureScreenshot(Out("shot3-tab.png"));
                    break;
                case 10:
                    Find.MainTabsRoot.EscapeCurrentTab(false);
                    BreakNextVisit = true;
                    Visit.Begin(original);
                    break;
                case 11:
                    BreakNextVisit = false;
                    Check(!Visit.Active && State() == before, "a failed visit leaves nothing behind: " + State());
                    GameDataSaveLoader.SaveGame("nctest-result");
                    string save = File.ReadAllText(GenFilePaths.FilePathForSavedGame("nctest-result"));
                    Check(save.Length > 1000 && !save.Contains("NC_SnapshotMap") && !save.Contains("NC_Visit") && !save.Contains("NC_NeighborSettlement"), "save file has no trace of the visited map");
                    Finish();
                    break;
            }
        }

        private static HashSet<int> Tiles() => Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().Select(n => n.Tile.tileId).ToHashSet();

        private void CheckDistances(int least, string when)
        {
            var neighbors = Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().Select(n => n.Tile).ToList();
            var homes = Find.WorldObjects.Settlements.Where(s => s.Faction == Faction.OfPlayer).Select(s => s.Tile).ToList();
            int toHome = 999, between = 999;
            for (int i = 0; i < neighbors.Count; i++)
            {
                foreach (var home in homes) toHome = Math.Min(toHome, Find.WorldGrid.TraversalDistanceBetween(neighbors[i], home, true, 200));
                for (int j = 0; j < i; j++) between = Math.Min(between, Find.WorldGrid.TraversalDistanceBetween(neighbors[i], neighbors[j], true, 200));
            }
            Check(neighbors.Count > 1 && toHome >= least && between >= least,
                when + ": " + neighbors.Count + " neighbors, tiles to " + homes.Count + " homes " + toHome + ", between neighbors " + between);
        }

        public static void CloseDialogs()
        {
            foreach (Window w in Find.WindowStack.Windows.Where(w => w.layer == WindowLayer.Dialog).ToList()) w.Close(false);
        }

        private static string State() => "maps " + Find.Maps.Count + ", pocket " + Find.World.pocketMaps.Count
            + ", colonists " + PawnsFinder.AllMaps_FreeColonists.Count;

        private static void Look(Snapshot s, Map map)
        {
            var people = s.Pawns.Where(p => p.Humanlike).ToList();
            var cell = people.Count == 0 ? map.Center : new IntVec3(people[0].X, 0, people[0].Z);
            CameraJumper.TryJump(cell, map, CameraJumper.MovementMode.Cut);
            Find.CameraDriver.SetRootSize(18f);
        }

        private void ReportFilter(Map map)
        {
            foreach (var g in map.listerThings.AllThings.Where(t => !Vanilla.Is(t.def)).GroupBy(t => t.def))
                Say("not vanilla: " + g.Key.defName + " x" + g.Count() + " from " + (g.Key.modContentPack?.Name ?? "(none)"));
            foreach (var g in map.terrainGrid.topGrid.Where(t => t != null && !Vanilla.Is(t)).GroupBy(t => t))
                Say("not vanilla terrain: " + g.Key.defName + " x" + g.Count() + " from " + (g.Key.modContentPack?.Name ?? "(none)"));
        }

        private void Compare()
        {
            Snapshot copy = Exporter.Capture(Visit.Map);
            Say("skipped " + GenStep_BuildSnapshot.Skipped);
            foreach (var p in typeof(Snapshot).GetProperties().Where(p => p.PropertyType == typeof(CellLayer)))
            {
                int cells = original.SizeX * original.SizeZ;
                string[] a = Expand((CellLayer)p.GetValue(original), cells), b = Expand((CellLayer)p.GetValue(copy), cells);
                int diff = Enumerable.Range(0, cells).Count(i => a[i] != b[i]);
                Check(diff == 0, "layer " + p.Name + " differs in " + diff + " cells");
            }
            var left = Count(original.Things);
            foreach (var pair in Count(copy.Things)) left[pair.Key] = left.GetValueOrDefault(pair.Key) - pair.Value;
            var wrong = left.Where(p => p.Value != 0).ToList();
            Check(wrong.Count == 0, "things that differ: " + wrong.Count);
            foreach (var p in wrong.Take(40)) Say("   " + p.Value + " " + p.Key);

            var pawns = Visit.Map.mapPawns.AllPawnsSpawned.ToList();
            Check(pawns.Count == original.Pawns.Count, "pawns " + pawns.Count + " of " + original.Pawns.Count);
            foreach (PawnData d in original.Pawns.Where(p => p.Humanlike))
            {
                Pawn pawn = pawns.FirstOrDefault(p => p.Name is NameTriple n && n.Nick == d.Nick && n.First == d.First && n.Last == d.Last);
                if (pawn == null) { Check(false, "a colonist is missing"); continue; }
                string bad = Differences(d, pawn);
                Check(bad == "", "colonist matches " + bad);
                var random = new List<string>();
                for (int i = 0; i < 40; i++)
                {
                    Pawn again = PawnBuilder.Build(d);
                    random.Add(Differences(d, again));
                    Find.WorldPawns.PassToWorld(again, RimWorld.Planet.PawnDiscardDecideMode.Discard);
                }
                Check(random.All(r => r == ""), "built 40 times, wrong " + random.Count(r => r != "") + ": " + string.Join(" / ", random.Where(r => r != "").Distinct().Take(3)));
            }
        }

        private static string Differences(PawnData d, Pawn pawn)
        {
            var bad = new List<string>();
            foreach (SkillData s in d.Skills)
            {
                SkillRecord r = pawn.skills.GetSkill(Vanilla.Find<SkillDef>(s.Def));
                if (r.levelInt != s.Level || (int)r.passion != s.Passion) bad.Add(s.Def);
            }
            var traits = pawn.story.traits.allTraits.Where(t => t.sourceGene == null).Select(t => t.def.defName + t.Degree).OrderBy(x => x);
            if (!traits.SequenceEqual(d.Traits.Select(t => t.Def + t.Degree).OrderBy(x => x))) bad.Add("traits wanted [" + string.Join(" ", d.Traits.Select(t => t.Def + t.Degree)) + "] got [" + string.Join(" ", pawn.story.traits.allTraits.Select(t => t.def.defName + t.Degree + (t.sourceGene == null ? "" : "(gene)"))) + "]");
            if (pawn.story.bodyType.defName != d.Body || pawn.story.headType.defName != d.Head || pawn.story.hairDef.defName != d.Hair) bad.Add("looks");
            if (pawn.apparel.WornApparelCount != d.Apparel.Count) bad.Add("apparel wanted [" + string.Join(" ", d.Apparel.Select(a => a.Def)) + "] got [" + string.Join(" ", pawn.apparel.WornApparel.Select(a => a.def.defName)) + "]");
            if (pawn.ageTracker.AgeBiologicalYears != d.BiologicalTicks / 3600000) bad.Add("age");
            return string.Join(", ", bad);
        }

        private static Dictionary<string, int> Count(List<ThingData> things) =>
            things.GroupBy(t => JsonSerializer.Serialize(new { t.Def, t.Stuff, t.X, t.Z, t.Count, t.Quality, t.Paint, t.Style, t.Minified }))
                .ToDictionary(g => g.Key, g => g.Count());

        private static string[] Expand(CellLayer layer, int cells)
        {
            var result = new string[cells];
            layer.ForEach(cells, (i, p) => result[i] = layer.Palette[p]);
            return result;
        }

        private void Check(bool ok, string what)
        {
            if (!ok) failed = true;
            Say((ok ? "PASS " : "FAIL ") + what);
        }

        private static void Say(string line) => File.AppendAllText(Out("nctest.txt"), line + "\n");

        private void Finish()
        {
            Say(failed ? "RESULT FAIL" : "RESULT PASS");
            step = -1;
            Root.Shutdown();
        }
    }
}
#endif
