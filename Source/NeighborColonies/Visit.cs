using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    /// <summary>
    /// One visit: a temporary map that exists only while <see cref="Window_Visit"/> is open.
    /// The window blocks saving, so the map can never end up in a save file, and holds the game at normal speed.
    /// The player's own colony keeps running meanwhile.
    /// </summary>
    public static class Visit
    {
        private const string GeneratorName = "NC_SnapshotMap";
        private static Map map;
        private static Map returnMap;
        private static IntVec3 returnCell;
        private static TimeSpeed returnSpeed;
        private static bool returnToWorld;

        public static bool Active => map != null;
        public static Map Map => map;

        public static void Open(NeighborInfo info)
        {
            try
            {
                Begin(SnapshotFiles.Read(info.Path), info);
            }
            catch (Exception e)
            {
                Log.Error("[NeighborColonies] Open failed: " + e);
                Messages.Message("NC_LoadFailed".Translate(), MessageTypeDefOf.RejectInput, false);
            }
        }

        public static void Begin(Snapshot snapshot, NeighborInfo info = null)
        {
            if (Active) return;
            LongEventHandler.QueueLongEvent(() =>
            {
                try
                {
                    Build(snapshot, info);
                }
                catch (Exception e)
                {
                    Log.Error("[NeighborColonies] Visit failed: " + e);
                    // The half-built map may still have drawing work queued, so it can only be removed after that.
                    LongEventHandler.ExecuteWhenFinished(CleanUpFailure);
                }
            }, "NC_Working", false, null);
        }

        private static void CleanUpFailure()
        {
            try
            {
                // Removing a map that was never drawn throws, so draw it once if building did not get that far.
                Map broken = Find.Maps.FirstOrDefault(m => m.generatorDef?.defName == GeneratorName);
                broken?.mapDrawer.RegenerateEverythingNow();
            }
            catch (Exception e)
            {
                Log.Warning("[NeighborColonies] Could not draw the unfinished map: " + e.Message);
            }
            if (!Find.WindowStack.TryRemove(typeof(Window_Visit), false)) End();
            Messages.Message("NC_LoadFailed".Translate(), MessageTypeDefOf.RejectInput, false);
        }

        private static void Build(Snapshot snapshot, NeighborInfo info)
        {
            returnMap = Find.CurrentMap;
            returnCell = Find.CameraDriver.MapPosition;
            returnSpeed = Find.TickManager.CurTimeSpeed;
            returnToWorld = WorldRendererUtility.WorldSelected;
            GenStep_BuildSnapshot.Source = snapshot;
            try
            {
                map = PocketMapUtility.GeneratePocketMap(new IntVec3(snapshot.SizeX, 1, snapshot.SizeZ),
                    DefDatabase<MapGeneratorDef>.GetNamed(GeneratorName), null, returnMap);
            }
            finally
            {
                GenStep_BuildSnapshot.Source = null;
            }
            map.GetComponent<StrollComponent>().Start();
            if (GenStep_BuildSnapshot.Skipped > 0)
                Log.Message("[NeighborColonies] " + GenStep_BuildSnapshot.Skipped + " things could not be recreated.");

            Find.WindowStack.Add(new Window_Visit(Names.Title(snapshot), info, snapshot));
            Find.Selector.ClearSelection();
            Current.Game.CurrentMap = map;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            CameraJumper.TryHideWorld();
            CameraJumper.TryJump(FocusCell(snapshot), map, CameraJumper.MovementMode.Cut);
        }

        private static IntVec3 FocusCell(Snapshot s)
        {
            var people = s.Pawns.Where(p => p != null && p.Humanlike).ToList();
            if (people.Count == 0) return map.Center;
            var cell = new IntVec3((int)people.Average(p => p.X), 0, (int)people.Average(p => p.Z));
            return cell.InBounds(map) ? cell : map.Center;
        }

        /// <summary>Removes the map and everything in it. Safe to call when no visit is running.</summary>
        public static void End()
        {
            Map leaving = map;
            map = null;
            if (Current.Game == null) return;
            // If building failed halfway, the game already holds the map although we never received it.
            if (leaving == null) leaving = Find.Maps.FirstOrDefault(m => m.generatorDef?.defName == GeneratorName);
            if (leaving == null || !Find.Maps.Contains(leaving)) return;

            // Someone who left by jumping to another map, for example from a raid letter, stays where they jumped.
            bool goBack = Find.CurrentMap == leaving && returnMap != null && Find.Maps.Contains(returnMap);
            if (goBack) Find.Selector.ClearSelection();
            Find.Targeter.StopTargeting();
            Find.DesignatorManager.Deselect();
            List<Pawn> visited = leaving.mapPawns.AllPawns.ToList();
            // When someone with several children is discarded, the game notes the family in the save.
            foreach (Pawn pawn in visited) pawn.relations?.ClearAllRelations();
            // Left alone, the game would treat these pawns as lost people and keep them as world pawns.
            foreach (Pawn pawn in visited)
            {
                try
                {
                    if (pawn.Spawned) pawn.DeSpawn();
                    if (!Find.WorldPawns.Contains(pawn)) Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.Discard);
                }
                catch (Exception e)
                {
                    Log.Warning("[NeighborColonies] Could not discard " + pawn + ": " + e);
                }
            }
            if (goBack) Current.Game.CurrentMap = returnMap;
            try
            {
                PocketMapUtility.DestroyPocketMap(leaving);
            }
            catch (Exception e)
            {
                Log.Error("[NeighborColonies] Error while removing the visited map: " + e);
            }
            if (goBack)
            {
                CameraJumper.TryJump(returnCell, returnMap, CameraJumper.MovementMode.Cut);
                if (returnToWorld) CameraJumper.TryShowWorld();
            }
            // A pause during the visit, by the player or by a raid letter, stays a pause.
            if (!Find.TickManager.Paused) Find.TickManager.CurTimeSpeed = returnSpeed;
            returnMap = null;
        }
    }

    public class Window_Visit : Window
    {
        private readonly string title;
        private readonly NeighborInfo info;
        private readonly Snapshot snapshot;

        public Window_Visit(string title, NeighborInfo info, Snapshot snapshot)
        {
            this.snapshot = snapshot;
            this.title = title;
            this.info = info;
            layer = WindowLayer.GameUI;
            preventSave = true;
            preventCameraMotion = false;
            closeOnAccept = false;
            closeOnCancel = false;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = false;
            focusWhenOpened = false;
            draggable = true;
        }

        public override Vector2 InitialSize => new Vector2(460f + (info == null ? 0f : 100f) + (info?.Author == null ? 0f : 90f), 92f);

        protected override void SetInitialSizeAndPosition()
        {
            windowRect = new Rect((UI.screenWidth - InitialSize.x) / 2f, UI.screenHeight - 35f - InitialSize.y - 10f, InitialSize.x, InitialSize.y).Rounded();
        }

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            // While saving is blocked, the menu of a permadeath game offers to quit without saving.
            // Leaving first brings the normal save-and-quit buttons back.
            if (Find.MainTabsRoot.OpenTab == MainButtonDefOf.Menu || Find.CurrentMap != Visit.Map)
            {
                Close(false);
                return;
            }
            if (Find.TickManager.CurTimeSpeed > TimeSpeed.Normal) Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        }

        public override void DoWindowContents(Rect inRect)
        {
            var button = new Rect(inRect.xMax - 100f, inRect.y + 8f, 100f, 40f);
            var hide = new Rect(button.x - 90f, button.y, 80f, 40f);
            bool canHide = info?.Author != null;
            var favorite = new Rect((canHide ? hide : button).x - 100f, button.y, 90f, 40f);
            var text = new Rect(inRect.x, inRect.y, (info != null ? favorite : button).x - inRect.x - 10f, inRect.height);
            Text.Font = GameFont.Small;
            Widgets.Label(text.TopHalf(), Names.With("NC_Visiting", title).Truncate(text.width));
            GUI.color = Color.gray;
            Widgets.Label(text.BottomHalf(), "NC_TimeRuns".Translate());
            GUI.color = Color.white;
            if (info != null && Widgets.ButtonText(favorite, "NC_Favorite".Translate())) OpenFavorites();
            if (canHide && Widgets.ButtonText(hide, "NC_Hide".Translate())) Sharing.ConfirmBlock(info, () => Close());
            if (Widgets.ButtonText(button, "NC_Leave".Translate())) Close();
        }

        public void OpenFavorites() => Favorites.OpenMenu(info, snapshot);

        public override void PostClose()
        {
            base.PostClose();
            Visit.End();
        }
    }
}
