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
        private string modded;
        private string before;
        private bool failed, socialShown, characterShown, socialTaken, collapseShown, collapseTaken;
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
                    if (!GenCommandLine.TryGetCommandLineArg("ncload", out _)) MakeInteresting(home);
                    before = State();
                    Say("state before: " + before);
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    string path = Exporter.SaveToFile(home);
                    Say("save ms " + clock.ElapsedMilliseconds + ", bytes " + new FileInfo(path).Length);
                    modded = Vanilla.LastModded;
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
                    // The settings of the test folder remember own worlds from one run to the next.
                    string otherWorld = Guid.NewGuid().ToString("N");
                    otherSave.World = otherWorld;
                    string otherPath = Path.Combine(SnapshotFiles.Folder, "other" + SnapshotFiles.Extension);
                    SnapshotFiles.Write(otherSave, otherPath);
                    Check(NeighborFiles.All().Any(n => n.Id == "other-save-1"), "a file from someone else is listed");
                    NeighborMod.Settings.RememberWorld(otherWorld);
                    Check(NeighborFiles.All().All(n => n.Id != "other-save-1" && n.World != original.World), "exported files of own colonies are not listed, from this save or another");
                    File.Delete(otherPath);
                    Check(NeighborMod.Settings.IsOwnWorld(NeighborWorldComponent.Instance.Id), "a played world is remembered without saving a file");
                    // What a player sees who has files of a game that this version has never opened.
                    otherSave.World = "never-opened";
                    SnapshotFiles.Write(otherSave, otherPath);
                    NeighborWorldComponent.Instance.Sync();
                    NeighborSettlement leftover = NeighborWorldComponent.Instance.OnMap("other-save-1");
                    var labels = leftover.GetGizmos().OfType<Command>().Select(c => c.defaultLabel).ToList();
                    Check(labels.Contains("NC_FileDelete".Translate()) && !labels.Contains("NC_Hide".Translate()), "a file can be deleted from the world map: " + string.Join(", ", labels));
                    NeighborFiles.Delete(leftover.Info);
                    Check(!File.Exists(otherPath) && NeighborWorldComponent.Instance.OnMap("other-save-1") == null && NeighborFiles.All().All(n => n.Id != "other-save-1"),
                        "and is gone at once");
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
                    // Goes the whole way of a colony that is uploaded and downloaded.
                    Visit.Preview(Find.Maps.First(m => m.IsPlayerHome));
                    break;
                case 5:
                    Check(Visit.Active, "visit is active");
                    Check(Find.WindowStack.Windows.OfType<Window_Visit>().Single().Title == Names.Own(Names.Title(original)),
                        "the player's own colony can be seen as others see it: " + Find.WindowStack.Windows.OfType<Window_Visit>().Single().Title);
                    bool noted = Find.WindowStack.Windows.OfType<Window_Visit>().Single().Incomplete;
                    Say("note about missing content: " + noted + ", content from mods: " + original.Incomplete + ", last one: " + modded);
                    Check(noted == original.Incomplete, "the note only appears when something is missing");
                    Compare();
                    Look(original, Visit.Map);
                    visited = Visit.Map.mapPawns.AllPawnsSpawned.ToList();
                    spots = visited.Select(p => p.Position).ToList();
                    // A save can bring its own dialogs, which show up one after the other and pause the game.
                    CloseDialogs();
                    Pawn patient = visited.Where(p => p.RaceProps.Humanlike).OrderByDescending(p => p.health.hediffSet.hediffs.Count).First();
                    Find.Selector.Select(patient, false);
                    InspectPaneUtility.OpenTab(typeof(ITab_Pawn_Health));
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
                    if (!socialShown)
                    {
                        socialShown = true;
                        InspectPaneUtility.OpenTab(typeof(ITab_Pawn_Social));
                        wait = 30;
                        step--;
                        break;
                    }
                    if (!characterShown)
                    {
                        characterShown = true;
                        InspectPaneUtility.OpenTab(typeof(ITab_Pawn_Character));
                        wait = 30;
                        step--;
                        ScreenCapture.CaptureScreenshot(Out("shotC-social.png"));
                        break;
                    }
                    if (!socialTaken)
                    {
                        socialTaken = true;
                        ScreenCapture.CaptureScreenshot(Out("shotD-character.png"));
                        wait = 30;
                        step--;
                        break;
                    }
                    var window = Find.WindowStack.Windows.OfType<Window_Visit>().Single();
                    if (!collapseShown)
                    {
                        collapseShown = true;
                        window.Collapse(true);
                        Find.Selector.ClearSelection();
                        Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
                        wait = 40;
                        step--;
                        break;
                    }
                    if (!collapseTaken)
                    {
                        collapseTaken = true;
                        Check(Visit.Active && GameDataSaveLoader.SavingIsTemporarilyDisabled && Find.TickManager.CurTimeSpeed == TimeSpeed.Normal
                            && window.windowRect.width < 210f && window.windowRect.yMax <= UI.screenHeight - 35f, "a hidden panel keeps the visit going: " + window.windowRect);
                        ScreenCapture.CaptureScreenshot(Out("shotE-hidden.png"));
                        wait = 30;
                        step--;
                        break;
                    }
                    if (NeighborMod.Settings.CollapseVisit)
                    {
                        window.Collapse(false);
                        wait = 30;
                        step--;
                        break;
                    }
                    Check(window.windowRect.width > 500f && window.windowRect.yMax <= UI.screenHeight - 35f, "and opens again: " + window.windowRect);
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
            + ", colonists " + PawnsFinder.AllMaps_FreeColonists.Count + ", family records " + Find.RelationshipRecords.Records.Count
            + ", ideoligions " + Find.IdeoManager.IdeosListForReading.Count;

        /// <summary>Gives the colonists of a new game everything that is hard to copy.</summary>
        private static void MakeInteresting(Map home)
        {
            List<Pawn> p = home.mapPawns.FreeColonistsSpawned.ToList();
            BodyPartRecord Part(Pawn pawn, string def, int n = 0) => pawn.RaceProps.body.AllParts.Where(x => x.def.defName == def).ElementAt(n);
            Hediff Add(Pawn pawn, string def, BodyPartRecord part = null, float severity = -1f)
            {
                Hediff h = HediffMaker.MakeHediff(DefDatabase<HediffDef>.GetNamed(def), pawn, part);
                if (severity >= 0f) h.Severity = severity;
                pawn.health.AddHediff(h, part);
                return h;
            }
            Add(p[0], "BionicArm", Part(p[0], "Shoulder", 1));
            Add(p[0], "BionicEye", Part(p[0], "Eye", 0));
            Add(p[0], "PsychicAmplifier", Part(p[0], "Brain"));
            Add(p[0], "MissingBodyPart", Part(p[0], "Leg", 0));
            Add(p[0], "Gunshot", Part(p[0], "Torso"), 6f).TryGetComp<HediffComp_GetsPermanent>().IsPermanent = true;
            Add(p[0], "Cut", Part(p[0], "Torso"), 4f).Tended(0.8f, 1f);
            Add(p[1], "WoundInfection", Part(p[1], "Leg", 1), 0.4f);
            Add(p[1], "AlcoholAddiction");
            Add(p[1], "PegLeg", Part(p[1], "Leg", 0));
            Add(p[2], "Anesthetic", null, 1f);
            // A parent with two children is the case in which the game would keep a record.
            p[1].relations.AddDirectRelation(PawnRelationDefOf.Parent, p[0]);
            p[2].relations.AddDirectRelation(PawnRelationDefOf.Parent, p[0]);
            Pawn animal = home.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).FirstOrDefault(x => x.RaceProps.Animal);
            if (animal != null) animal.relations.AddDirectRelation(PawnRelationDefOf.Bond, p[1]);
            Faction empire = Faction.OfEmpire;
            if (empire != null) p[1].royalty.SetTitle(empire, DefDatabase<RoyalTitleDef>.GetNamed("Knight"), false, false, false);
            Precept_Role role = p[0].Ideo?.PreceptsListForReading.OfType<Precept_RoleSingle>().FirstOrDefault(r => r.def.leaderRole);
            if (role != null) role.Assign(p[0], false);
            ThingDef sword = DefDatabase<ThingDef>.GetNamedSilentFail("MeleeWeapon_MonoSwordBladelink");
            if (sword != null)
            {
                p[2].equipment.DestroyAllEquipment();
                p[2].equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(sword));
            }
            foreach (Apparel a in p[0].apparel.WornApparel) a.HitPoints = a.MaxHitPoints / 2;
        }

        private static void Look(Snapshot s, Map map)
        {
            var people = s.Pawns.Where(p => p.Humanlike).ToList();
            var cell = people.Count == 0 ? map.Center : new IntVec3(people[0].X, 0, people[0].Z);
            CameraJumper.TryJump(cell, map, CameraJumper.MovementMode.Cut);
            Find.CameraDriver.SetRootSize(18f);
        }

        private void ReportFilter(Map map)
        {
            foreach (Pawn p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                foreach (Hediff h in p.health.hediffSet.hediffs.Where(h => h.Visible && !Vanilla.Is(h.def)))
                    Say("not vanilla condition: " + p.LabelShort + " " + h.LabelCap + (h.Part == null ? "" : " @" + h.Part.Label) + " " + h.def.hediffClass.Name + " from " + (h.def.modContentPack?.Name ?? "(none)"));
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
            CompareDetails(pawns);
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

        private void CompareDetails(List<Pawn> pawns)
        {
            var unused = pawns.ToList();
            var inOrder = new List<Pawn>();
            foreach (PawnData d in original.Pawns)
            {
                // They have been walking for a moment already.
                Pawn match = unused.Where(p => p.RaceProps.Humanlike == d.Humanlike
                    && (d.Humanlike ? (p.Name as NameTriple)?.Nick == d.Nick : p.kindDef.defName == d.Kind && (p.Name == null || p.Name.ToStringFull == d.Nick)))
                    .OrderBy(p => (p.Position - new IntVec3(d.X, 0, d.Z)).LengthHorizontalSquared).FirstOrDefault();
                if (match == null) { Check(false, "no copy at the place of " + (d.Nick ?? d.Kind)); return; }
                unused.Remove(match);
                inOrder.Add(match);
            }
            List<PawnData> copies = Exporter.CapturePawns(inOrder);
            int conditions = 0, relations = 0;
            var wrong = new List<string>();
            for (int i = 0; i < copies.Count; i++)
            {
                PawnData a = original.Pawns[i], b = copies[i];
                conditions += a.Health.Count;
                relations += a.Relations?.Count ?? 0;
                void Same(string what, object x, object y)
                {
                    string left = JsonSerializer.Serialize(x), right = JsonSerializer.Serialize(y);
                    if (left != right) wrong.Add((a.Nick ?? a.Kind) + " " + what + "\n     " + left + "\n     " + right);
                }
                Same("health", a.Health.Select(Rounded), b.Health.Select(Rounded));
                Same("downed", a.Downed, b.Downed);
                Same("relations", Direct(a), Direct(b));
                if (!a.Humanlike) continue;
                Same("apparel", a.Apparel.Select(Rounded).OrderBy(x => x), b.Apparel.Select(Rounded).OrderBy(x => x));
                Same("weapon", Rounded(a.Weapon), Rounded(b.Weapon));
                Same("abilities", (a.Abilities ?? new List<string>()).OrderBy(x => x), (b.Abilities ?? new List<string>()).OrderBy(x => x));
                Same("backstory", a.Childhood + a.Adulthood, b.Childhood + b.Adulthood);
                string shown = inOrder[i].GetInspectString();
                Same("ideoligion of the visitor's world", null, inOrder[i].Ideo?.name);
                Same("work the copy cannot do but the original can", 0, b.Incapable & ~a.Incapable);
                if ((a.Incapable & ~b.Incapable) != 0 && !shown.Contains(Names.With("NC_AlsoIncapable", ""))) wrong.Add(a.Nick + ": missing work limits are not shown");
                foreach (string text in new[] { a.Ideo, a.Role }) if (text != null && !shown.Contains(text)) wrong.Add(a.Nick + ": not shown: " + text);
                Say("   " + a.Nick + (a.Downed ? " (down)" : "") + ": " + string.Join(", ", inOrder[i].health.hediffSet.hediffs.Where(h => h.Visible).Select(h => h.LabelCap + (h.Part == null ? "" : " @" + h.Part.Label)).Take(12)));
                Say("      " + shown.Replace("\n", " | ") + (inOrder[i].equipment.Primary == null ? "" : " | " + inOrder[i].equipment.Primary.LabelCap));
            }
            Check(wrong.Count == 0, "details of " + copies.Count + " pawns: " + conditions + " conditions, " + relations + " relations, wrong " + wrong.Count);
            foreach (string w in wrong.Take(12)) Say("   " + w);
        }

        private static IEnumerable<string> Direct(PawnData d) =>
            (d.Relations ?? new List<RelationData>()).Where(r => r.Direct).Select(r => r.Def + r.Other).OrderBy(x => x);

        private static string Rounded(HediffData h) =>
            string.Join("/", h.Def, h.Part, h.PartIndex, h.Severity.ToString("0.00"), h.Level, h.Chemical, h.Fresh, h.LastInjury, h.Permanent, h.Pain, h.TendTicks, h.TendQuality.ToString("0.00"));

        private static string Rounded(ThingData t) => t == null ? "" :
            string.Join("/", t.Def, t.Stuff, t.Quality, t.Style, (t.Condition ?? 1f).ToString("0.0"), t.Tainted, t.Name, t.WeaponColor, string.Join(",", t.WeaponTraits ?? new List<string>()));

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
