#if SELFTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using RimWorld;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    /// <summary>
    /// The self-test for sharing, run instead of the normal one with -ncserver=http://127.0.0.1:port.
    /// Plays two friends itself and leaves nothing on the server.
    /// </summary>
    public static class ServerTest
    {
        private const string PublicId = "friend-public-1", HiddenId = "friend-hidden-1";
        private static readonly string publicKey = NewKey(), hiddenKey = NewKey();
        private static List<SharingClient.Colony> listed;
        private static string ownId, ownCode, firstUpload;
        private static Uri server;
        private static int tries, files;
        private static Snapshot changing;
        private const string MovedId = "friend-moved-1";
        private static int movePart, oldTile;
        private static bool menuOpen, swapped, asked;
        private static Map second;
        private static Snapshot Copy(string id)
        {
            Snapshot copy = Exporter.Capture(Find.Maps.First(m => m.IsPlayerHome));
            copy.Id = id;
            return copy;
        }
        private static DateTime keptAt;

        /// <summary>Set when a step has to be repeated, because the real server shows changes only after a while.</summary>
        public static bool Again { get; private set; }

        public static bool Wanted() => GenCommandLine.TryGetCommandLineArg("ncserver", out _);

        private static NeighborSettings Settings => NeighborMod.Settings;
        private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        private static NeighborInfo Shown(string id) => Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().FirstOrDefault(n => n.Info.Id == id)?.Info;
        private static int FileCount() => Directory.GetFiles(SnapshotFiles.SharedFolder).Length;
        private static void Fetch() => listed = Task.Run(SharingClient.List).Result;
        private static SharingClient.Colony Own() => listed.FirstOrDefault(c => c.Id == ownId);
        private static bool Works(string code) => Task.Run(() => SharingClient.CodeWorks(code)).Result;
        private static void Do(Func<Task> work) => Task.Run(work).Wait();
        private static void Picture(string name) => ScreenCapture.CaptureScreenshot(Path.Combine(GenFilePaths.SaveDataFolderPath, name));

        private static bool WaitFor(bool ready, bool refresh, Action<string> say)
        {
            Again = !ready && ++tries < 40;
            if (Again)
            {
                if (refresh) Sharing.RefreshNow();
                say("waiting");
                return true;
            }
            if (tries > 0) say("waited " + tries + " times");
            tries = 0;
            return false;
        }

        private static void CheckState(bool wanted, Visibility visibility, Action<bool, string> check)
        {
            string state = Sharing.StateOf(ownId, out bool online);
            check(online == wanted && (!wanted || state.Contains(NeighborMod.Label(visibility))), "the player is told: " + state);
        }

        private static void ComeAndGo(Action<bool, string> check, Action<string> say)
        {
            NeighborWorldComponent world = NeighborWorldComponent.Instance;
            NeighborInfo info = Shown(PublicId);
            int tile = world.OnMap(PublicId).Tile;
            world.TryGetStay(info, out bool away, out int days);
            check(!away && days >= 10 && days <= 30, "a new colony is here for " + days + " days");
            say(world.OnMap(PublicId).GetInspectString());
            int left = days * GenDate.TicksPerDay;
            NeighborWorldComponent.TestTicks = left - 2 * GenDate.TicksPerDay;
            world.WorldComponentTick();
            check(Shown(PublicId) != null, "it stays until then");
            NeighborWorldComponent.TestTicks = left;
            world.WorldComponentTick();
            world.TryGetStay(info, out away, out days);
            check(Shown(PublicId) == null && away && days >= 29 && days <= 30, "then it leaves for " + days + " days");
            check(NeighborFiles.All().Any(n => n.Id == PublicId && world.IsAway(n)), "the list still knows it");
            say(info.Line);
            Favorites.Follow(info.Author, info.Title);
            check(Shown(PublicId) != null, "a followed colony is always here");
            Settings.Followed.Clear();
            world.Sync();
            check(Shown(PublicId) != null, "after following it starts a new stay");
            void Pass(int more)
            {
                NeighborWorldComponent.TestTicks += more * GenDate.TicksPerDay;
                world.WorldComponentTick();
                world.TryGetStay(info, out away, out days);
            }
            Pass(30);
            check(Shown(PublicId) == null && away, "it leaves again");
            GameDataSaveLoader.SaveGame("nctest-away");
            string save = File.ReadAllText(GenFilePaths.FilePathForSavedGame("nctest-away"));
            check(save.Contains("<began>") && save.Contains("<away>"), "the save remembers who is away");
            Pass(days);
            check(Shown(PublicId) != null && world.OnMap(PublicId).Tile == tile, "it returns to the same place");
            Pass(60 * 10 + 30);
            check(Shown(PublicId) == null, "a long time passes correctly");

            Settings.AwayDays = 0;
            NeighborMod.Instance.WriteSettings();
            check(Shown(PublicId) != null && !info.ComesAndGoes, "0 days away means always here");
            Settings.StayDays = 5;
            Settings.AwayDays = 100;
            Settings.Announce = true;
            NeighborMod.Instance.WriteSettings();
            world.TryGetStay(info, out away, out days);
            check(!away && days <= 5, "changed settings apply at once: " + days + " days");
            Pass(5);
            check(away && days > 90 && days <= 100, "and to the time away: " + days + " days");
            Pass(days);
            check(Shown(PublicId) != null, "it returns with a message");
            Pass(5);
            Settings.ResetNeighbors();
            NeighborMod.Instance.WriteSettings();
            world.TryGetStay(info, out away, out days);
            check(away && days <= 30, "the defaults are back: " + days + " days");
            Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("NC_Neighbors"));
        }

        /// <summary>Returns false when there is nothing left to do.</summary>
        public static bool Run(int step, Action<bool, string> check, Action<string> say)
        {
            Again = false;
            switch (step)
            {
                case 0:
                    Find.TickManager.Pause();
                    check(Settings.Share != Visibility.Undecided || Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Any(w => w.buttonCText != null),
                        "a new player is asked about sharing");
                    SelfTest.CloseDialogs();
                    server = SharingClient.Server;
                    Settings.Codes.Clear();
                    Settings.Blocked.Clear();
                    Settings.Followed.Clear();
                    foreach (NeighborInfo old in NeighborFiles.All().Where(n => n.Kept)) Favorites.Delete(old);
                    Settings.Receive = true;
                    Sharing.SetVisibility(Visibility.Off);
                    Map home = Find.Maps.First(m => m.IsPlayerHome);
                    ownId = Exporter.IdOf(home);
                    ownCode = SharingClient.CodeOf(Settings.OwnerKey);
                    foreach (string id in new[] { PublicId, HiddenId })
                    {
                        Snapshot friend = Exporter.Capture(home);
                        friend.Id = id;
                        friend.World = "friend";
                        friend.Faction = id;
                        if (id == PublicId) changing = friend;
                        Do(() => SharingClient.Upload(id == PublicId ? publicKey : hiddenKey, friend, id == HiddenId));
                    }
                    GameDataSaveLoader.SaveGame("nctest-server");
                    return true;
                case 1:
                    if (WaitFor(Shown(PublicId) != null, true, say)) return true;
                    Fetch();
                    check(Shown(PublicId) != null, "a public colony appears without any setup");
                    check(Own() == null && !Works(ownCode), "nothing is uploaded while sharing is off");
                    ComeAndGo(check, say);
                    check(Shown(HiddenId) == null && listed.All(c => c.Id != HiddenId), "an unlisted colony is not visible to others");
                    check(Sharing.AddCode("nonsense") != null, "nonsense is not accepted as a code");
                    check(Sharing.AddCode("  " + SharingClient.CodeOf(hiddenKey).ToUpperInvariant() + " ") == null, "a pasted code is accepted");
                    return true;
                case 2:
                    if (NeighborWorldComponent.TestTicks > 0)
                    {
                        Picture("shotA-away.png");
                        Again = true;
                        NeighborWorldComponent.TestTicks = -1;
                        return true;
                    }
                    if (NeighborWorldComponent.TestTicks < 0)
                    {
                        Find.MainTabsRoot.EscapeCurrentTab(false);
                        NeighborWorldComponent.TestTicks = 0;
                        NeighborWorldComponent.Instance.TestForget();
                        NeighborWorldComponent.Instance.Sync();
                    }
                    if (WaitFor(Shown(HiddenId) != null, true, say)) return true;
                    check(!Shown(HiddenId).ComesAndGoes && Shown(PublicId).ComesAndGoes, "a colony added by code does not come and go");
                    Settings.AddedComeAndGo = true;
                    check(Shown(HiddenId).ComesAndGoes, "unless the settings say so");
                    Settings.AddedComeAndGo = false;
                    check(Shown(HiddenId)?.Code != null, "the unlisted colony appears with its code");
                    Sharing.SetVisibility(Visibility.Public);
                    return true;
                case 3:
                    Fetch();
                    if (WaitFor(Own() != null, false, say)) return true;
                    firstUpload = Own()?.UpdatedAt;
                    CheckState(true, Visibility.Public, check);
                    check(firstUpload != null && !Works(ownCode), "choosing public uploads the colony, status: " + Sharing.Status);
                    check(Shown(ownId) == null, "own colony is not a neighbor");
                    Settings.TestAgreedToLess();
                    Sharing.ShareHome(true);
                    check(!Sharing.Busy && !Settings.HasAgreed, "someone who agreed to share less uploads nothing new");
                    Settings.Agree();
                    GameDataSaveLoader.SaveGame("nctest-server");
                    Settings.Uploaded.Add("another-save-0");
                    Snapshot another = Copy("another-save-0");
                    Do(() => SharingClient.Upload(Settings.OwnerKey, another, false));
                    return true;
                case 4:
                    Fetch();
                    if (!swapped)
                    {
                        // The same player uploads from another save: that one replaces the first.
                        if (WaitFor(Own() == null && listed.Any(c => c.Id == "another-save-0"), false, say)) return true;
                        check(Own() == null && listed.Count(c => c.Author == SharingClient.AuthorOf(Settings.OwnerKey)) == 1, "another colony of the same player takes the place of the first");
                        swapped = true;
                        Again = true;
                        Sharing.ShareHome(true);
                        return true;
                    }
                    if (WaitFor(Own() != null && listed.All(c => c.Id != "another-save-0"), false, say)) return true;
                    check(Own() != null && listed.All(c => c.Id != "another-save-0") && Settings.Uploaded.Count == 1, "and the other way round, with nothing left behind");
                    firstUpload = Own()?.UpdatedAt;
                    Sharing.GameLoadedOrSaved();
                    Again = !asked;
                    asked = true;
                    if (Again) return true;
                    check(Own()?.UpdatedAt == firstUpload, "saving right away does not upload again");
                    Sharing.SetVisibility(Visibility.Unlisted);
                    return true;
                case 5:
                    Fetch();
                    if (WaitFor(Own() == null && Works(ownCode), false, say)) return true;
                    CheckState(true, Visibility.Unlisted, check);
                    check(Own() == null && Works(ownCode), "choosing unlisted removes it from the list and opens its code");
                    check(Sharing.AddCode(ownCode) != null, "the own code is refused with a message");
                    Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("NC_Neighbors"));
                    return true;
                case 6:
                    Picture("shot5-shared.png");
                    return true;
                case 7:
                    Find.MainTabsRoot.EscapeCurrentTab(false);
                    Find.WindowStack.Add(new Dialog_ModSettings(NeighborMod.Instance));
                    return true;
                case 8:
                    Picture("shot6-settings.png");
                    return true;
                case 9:
                    Find.WindowStack.TryRemove(typeof(Dialog_ModSettings), false);
                    NeighborMod.AskVisibility();
                    return true;
                case 10:
                    Picture("shot7-ask.png");
                    return true;
                case 11:
                    Find.WindowStack.TryRemove(typeof(Dialog_MessageBox), false);
                    Visit.Open(Shown(PublicId));
                    return true;
                case 12:
                    check(Visit.Active && GenStep_BuildSnapshot.Skipped == 0, "a downloaded colony can be visited");
                    check(!((NeighborSettlement)NeighborWorldComponent.Instance.OnMap(PublicId)).GetGizmos().OfType<Command>().Any(c => c.defaultLabel == "NC_Favorite".Translate()),
                        "favorites cannot be added from the world map");
                    Find.WindowStack.Windows.OfType<Window_Visit>().Single().OpenFavorites();
                    Again = !menuOpen;
                    menuOpen = true;
                    if (Again) return true;
                    Picture("shot8-visit.png");
                    return true;
                case 13:
                    NeighborInfo target = Shown(PublicId);
                    Find.WindowStack.TryRemove(typeof(Window_Visit), false);
                    FloatMenuOption[] offered = null;
                    Find.WindowStack.TryRemove(typeof(FloatMenu), false);
                    offered = Favorites.Options(target, changing).ToArray();
                    check(offered.Length == 2, "a visitor can keep or follow");
                    foreach (FloatMenuOption option in offered) option.action();
                    check(Settings.IsFollowed(target.Author), "the menu follows the person");
                    check(NeighborFiles.All().Count(n => n.Kept) == 1, "a downloaded colony can be kept");
                    Sharing.Block(target.Author, target.Title);
                    check(!File.Exists(target.Path) && Shown(PublicId) == null && NeighborFiles.All().All(n => n.Id != PublicId), "blocking hides the person at once");
                    check(!Settings.IsFollowed(target.Author) && NeighborFiles.All().All(n => !n.Kept), "blocking also ends following and hides what was kept");
                    check(Shown(HiddenId) != null, "others stay visible");
                    Sharing.RefreshNow();
                    return true;
                case 14:
                    check(Shown(PublicId) == null, "a blocked person does not come back");
                    Sharing.Unblock(SharingClient.AuthorOf(publicKey));
                    return true;
                case 15:
                    if (WaitFor(Shown(PublicId) != null, true, say)) return true;
                    check(Shown(PublicId) != null, "unblocking brings the person back");
                    Sharing.RemoveCode(SharingClient.CodeOf(hiddenKey));
                    check(Shown(HiddenId) == null, "removing a code hides its colony");
                    files = FileCount();
                    SharingClient.Server = new Uri("http://127.0.0.1:9");
                    Sharing.RefreshNow();
                    return true;
                case 16:
                    check(FileCount() == files && Shown(PublicId) != null, "an unreachable server deletes nothing, status: " + Sharing.Status);
                    Sharing.SetVisibility(Visibility.Off);
                    return true;
                case 17:
                    CheckState(true, Visibility.Unlisted, check);
                    check(Settings.TakeDown.Contains(ownId), "a failed removal is remembered");
                    SharingClient.Server = server;
                    Do(() => SharingClient.Delete(publicKey, PublicId));
                    Do(() => SharingClient.Delete(hiddenKey, HiddenId));
                    GameDataSaveLoader.SaveGame("nctest-server");
                    return true;
                case 18:
                    Fetch();
                    if (WaitFor(Own() == null && !Works(ownCode) && listed.All(c => c.Id != PublicId) && Shown(PublicId) == null, true, say)) return true;
                    check(NeighborFiles.All().Count(n => n.Kept) == 1, "a kept colony outlives the one on the server");
                    CheckState(false, Visibility.Off, check);
                    check(Settings.TakeDown.Count == 0 && Settings.Uploaded.Count == 0 && !Works(ownCode), "the removal is repeated with the next save");
                    check(Shown(PublicId) == null, "a colony removed from the server disappears");
                    say("left on the server: " + listed.Count);

                    Settings.Receive = false;
                    Favorites.Follow(SharingClient.AuthorOf(publicKey), PublicId);
                    Do(() => SharingClient.Upload(publicKey, changing, false));
                    return true;
                case 19:
                    if (WaitFor(Shown(PublicId) != null, true, say)) return true;
                    check(Shown(PublicId)?.Favorite == true, "a followed person is shown even when others are not received");
                    keptAt = changing.SavedAt;
                    changing.SavedAt = keptAt.AddMinutes(5);
                    Do(() => SharingClient.Upload(publicKey, changing, false));
                    return true;
                case 20:
                    if (WaitFor(Shown(PublicId)?.SavedAt == changing.SavedAt, true, say)) return true;
                    check(Shown(PublicId)?.SavedAt == changing.SavedAt, "a followed colony changes with an update");
                    check(NeighborFiles.All().Single(n => n.Kept).SavedAt == keptAt, "the kept colony does not");
                    Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("NC_Neighbors"));
                    return true;
                case 21:
                    if (movePart == 0)
                    {
                        Picture("shot9-favorites.png");
                        // A gravship lands elsewhere: the same person, another map, another place.
                        oldTile = NeighborWorldComponent.Instance.OnMap(PublicId).Tile.tileId;
                        changing.Id = MovedId;
                        changing.Longitude = changing.Longitude > 0f ? changing.Longitude - 90f : changing.Longitude + 90f;
                        changing.SavedAt = changing.SavedAt.AddMinutes(5);
                        Do(() => SharingClient.Upload(publicKey, changing, false));
                        movePart = 1;
                        Again = true;
                        return true;
                    }
                    if (movePart == 1)
                    {
                        if (WaitFor(Shown(MovedId) != null, true, say)) return true;
                        NeighborSettlement moved = NeighborWorldComponent.Instance.OnMap(MovedId);
                        float distance = moved == null ? 0f : Find.WorldGrid.ApproxDistanceInTiles(moved.Tile, new RimWorld.Planet.PlanetTile(oldTile, Find.WorldGrid.Surface));
                        check(moved != null && distance > 20f, "someone who moved is shown at the new place, tiles away: " + Mathf.RoundToInt(distance));
                        check(Shown(PublicId) == null && NeighborFiles.All().Count(n => n.Author == moved?.Info.Author && !n.Kept) == 1
                            && Directory.GetFiles(SnapshotFiles.SharedFolder).All(f => !f.Contains(PublicId)), "and no longer at the old one, although they are followed");
                        check(NeighborFiles.All().Count(n => n.Kept && n.Id == PublicId) == 1, "what was kept of the old place stays in the list");
                        changing.Id = PublicId;
                        changing.SavedAt = changing.SavedAt.AddMinutes(5);
                        Do(() => SharingClient.Upload(publicKey, changing, false));
                        movePart = 2;
                        Again = true;
                        return true;
                    }
                    if (WaitFor(Shown(PublicId) != null && Shown(MovedId) == null, true, say)) return true;
                    check(Shown(PublicId) != null && Shown(MovedId) == null, "moving back works as well");
                    return true;
                case 22:
                    Find.MainTabsRoot.EscapeCurrentTab(false);
                    Do(() => SharingClient.Delete(publicKey, PublicId));
                    return true;
                case 23:
                    Fetch();
                    if (WaitFor(listed.All(c => c.Id != PublicId), false, say)) return true;
                    Sharing.RefreshNow();
                    return true;
                case 24:
                    check(Shown(PublicId) != null, "the last version of a followed colony stays");
                    Favorites.Unfollow(SharingClient.AuthorOf(publicKey));
                    return true;
                case 25:
                    check(Shown(PublicId) == null, "it goes when the player stops following");
                    foreach (NeighborInfo old in NeighborFiles.All().Where(n => n.Kept)) Favorites.Delete(old);
                    check(NeighborFiles.All().All(n => !n.Kept), "a kept colony can be deleted");
                    // As if this version had just been installed over an earlier one.
                    var earlier = new NeighborSettings();
                    earlier.Uploaded.Add("earlier-world-3");
                    string settingsFile = Path.Combine(GenFilePaths.SaveDataFolderPath, "nctest-settings.xml");
                    Scribe.saver.InitSaving(settingsFile, "SettingsBlock");
                    try { Scribe_Deep.Look(ref earlier, "ModSettings"); } finally { Scribe.saver.FinalizeSaving(); }
                    earlier = null;
                    Scribe.loader.InitLoading(settingsFile);
                    try { Scribe_Deep.Look(ref earlier, "ModSettings"); } finally { Scribe.loader.FinalizeLoading(); }
                    check(earlier != null && earlier.IsOwnWorld("earlier-world"), "worlds of earlier uploads are recognised after an update");
                    Settings.Receive = true;
                    Sharing.SetVisibility(Visibility.Public);
                    Map first = Find.Maps.First(m => m.IsPlayerHome);
                    var surface = Find.WorldGrid.Surface;
                    var tile = Enumerable.Range(0, surface.TilesCount).Select(i => new RimWorld.Planet.PlanetTile(i, surface))
                        .First(i => Find.WorldGrid.ApproxDistanceInTiles(i, first.Tile) > 8f && RimWorld.Planet.TileFinder.IsValidTileForNewSettlement(i));
                    RimWorld.Planet.SettleUtility.AddNewHome(tile, Faction.OfPlayer);
                    LongEventHandler.QueueLongEvent(() => second = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(100, 1, 100), null), "NC_Working", false, null);
                    return true;
                case 26:
                    Fetch();
                    if (WaitFor(Own() != null, false, say)) return true;
                    check(Sharing.SharedHome() == Find.Maps.First(m => m.IsPlayerHome), "with two colonies, the one that is online stays the shared one");
                    say(Sharing.StateOf(Exporter.IdOf(second), out _));
                    Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("NC_Neighbors"));
                    return true;
                case 27:
                    Picture("shotB-two.png");
                    return true;
                case 28:
                    Thing engine = ThingMaker.MakeThing(ThingDefOf.GravEngine);
                    engine.SetFactionDirect(Faction.OfPlayer);
                    GenSpawn.Spawn(engine, second.Center, second);
                    var online = Settings.Online.ToDictionary(p => p.Key, p => p.Value);
                    Settings.Online.Clear();
                    Settings.Chosen = "a map that the ship has left";
                    check(Sharing.SharedHome() != second, "without a ship, the largest colony is the main one");
                    Settings.Ship = Sharing.ShipOf(second);
                    check(Settings.Ship != null && Sharing.SharedHome() == second, "a gravship stays the main colony after it has moved");
                    Settings.Ship = null;
                    Settings.Online = online;
                    Sharing.Choose(second);
                    return true;
                case 29:
                    Fetch();
                    if (WaitFor(Own() == null && listed.Any(c => c.Id == Exporter.IdOf(second)), false, say)) return true;
                    Sharing.StateOf(ownId, out bool firstOnline);
                    Sharing.StateOf(Exporter.IdOf(second), out bool secondOnline);
                    check(!firstOnline && secondOnline && Settings.Uploaded.Count == 1, "the player can pick the other one, which replaces the first");
                    check(listed.Count(c => c.Author == SharingClient.AuthorOf(Settings.OwnerKey)) == 1, "others see only the main colony");
                    check(Settings.Ship == Sharing.ShipOf(second), "the ship of the shared colony is remembered");
                    Sharing.SetVisibility(Visibility.Off);
                    return true;
                case 30:
                    Fetch();
                    if (WaitFor(listed.Count == 0, false, say)) return true;
                    check(Settings.Uploaded.Count == 0 && Settings.Online.Count == 0, "nothing is left on the server");
                    return false;
            }
            return false;
        }
    }
}
#endif
