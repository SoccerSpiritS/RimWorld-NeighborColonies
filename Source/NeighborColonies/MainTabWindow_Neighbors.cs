using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    public class MainTabWindow_Neighbors : MainTabWindow
    {
        private const float RowHeight = 58f;
        private readonly List<NeighborInfo> entries = new List<NeighborInfo>();
        private Vector2 scroll;
        private int seenVersion;
        private string code = "";

        public override Vector2 RequestedTabSize => new Vector2(1000f, 640f);

        public override void PreOpen()
        {
            base.PreOpen();
            Refresh();
        }

        private void Refresh()
        {
            seenVersion = Sharing.Version;
            entries.Clear();
            NeighborWorldComponent.Instance.Sync();
            entries.AddRange(NeighborFiles.All().OrderBy(NeighborWorldComponent.Instance.IsAway));
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (seenVersion != Sharing.Version) Refresh();
            Text.Font = GameFont.Small;
            DrawFileButtons(new Rect(inRect.x, inRect.y, inRect.width, 36f));
            DrawSharing(new Rect(inRect.x, inRect.y + 44f, inRect.width, 36f));

            float top = inRect.y + 92f;
            Map preview = null;
            foreach (Map home in Sharing.Homes().Take(3))
            {
                if (DrawOwn(new Rect(inRect.x, top, inRect.width, RowHeight - 4f), home)) preview = home;
                top += RowHeight;
            }
            top += 6f;
            var list = new Rect(inRect.x, top, inRect.width, inRect.yMax - 28f - top);
            GUI.color = Color.gray;
            Widgets.Label(new Rect(inRect.x, inRect.yMax - 24f, inRect.width, 24f), Sharing.Status.Truncate(inRect.width));
            GUI.color = Color.white;
            if (entries.Count == 0) Widgets.Label(list, "NC_NoFiles".Translate());
            else DrawList(list);
            if (preview == null) return;
            Close();
            Visit.Preview(preview);
        }

        private void DrawFileButtons(Rect row)
        {
            var export = new Rect(row.x, row.y, 170f, row.height);
            if (Widgets.ButtonText(export, "NC_SaveMine".Translate())) SaveMine();
            TooltipHandler.TipRegion(export, "NC_SaveMineDesc".Translate());
            if (Widgets.ButtonText(new Rect(row.x + 180f, row.y, 120f, row.height), "NC_OpenFolder".Translate()))
                Application.OpenURL(SnapshotFiles.Folder);
            if (Widgets.ButtonText(new Rect(row.x + 310f, row.y, 120f, row.height), "NC_Refresh".Translate()))
            {
                Refresh();
                Sharing.RequestRefresh(true);
            }
            var add = new Rect(row.xMax - 110f, row.y, 110f, row.height);
            var field = new Rect(row.x + 440f, row.y + 4f, add.x - row.x - 450f, row.height - 8f);
            code = Widgets.TextField(field, code);
            if (code.Length == 0)
            {
                GUI.color = Color.gray;
                Widgets.Label(new Rect(field.x + 6f, field.y + 3f, field.width - 6f, field.height), "NC_CodeHint".Translate());
                GUI.color = Color.white;
            }
            TooltipHandler.TipRegion(field, "NC_CodeTip".Translate());
            if (!Widgets.ButtonText(add, "NC_CodeAdd".Translate())) return;
            string problem = Sharing.AddCode(code);
            if (problem == null) code = "";
            else Messages.Message(problem, MessageTypeDefOf.RejectInput, false);
        }

        private static void DrawSharing(Rect row)
        {
            NeighborSettings settings = NeighborMod.Settings;
            if (Widgets.ButtonText(new Rect(row.x, row.y, 300f, row.height), "NC_ShareButton".Translate(NeighborMod.Label(settings.Share))))
                Find.WindowStack.Add(new Dialog_ModSettings(NeighborMod.Instance));
            if (!settings.IsSharing) return;
            if (Widgets.ButtonText(new Rect(row.x + 310f, row.y, 120f, row.height), "NC_ShareNow".Translate(), active: !Sharing.Busy))
                {
                if (settings.HasAgreed) Sharing.ShareHome(true);
                else NeighborMod.AskVisibility();
            }
            Map map = Find.CurrentMap;
            if (settings.Share != Visibility.Unlisted || map == null || !map.IsPlayerHome || !settings.Uploaded.Contains(Exporter.IdOf(map))) return;
            if (Widgets.ButtonText(new Rect(row.x + 440f, row.y, 160f, row.height), "NC_CodeCopy".Translate()))
            {
                GUIUtility.systemCopyBuffer = SharingClient.CodeOf(settings.OwnerKey);
                Messages.Message("NC_CodeCopied".Translate(), MessageTypeDefOf.TaskCompletion, false);
            }
        }

        /// <summary>Returns true if the player wants to see the colony the way others do.</summary>
        private static bool DrawOwn(Rect row, Map home)
        {
            string state = Sharing.StateOf(Exporter.IdOf(home), out bool online);
            Widgets.DrawBoxSolid(row, new Color(0.35f, 0.65f, 1f, 0.16f));
            var text = new Rect(row.x + 8f, row.y + 4f, row.width - 270f, 24f);
            Widgets.Label(text, Names.Own(Names.Title(Faction.OfPlayer.Name, Exporter.ColonyName(home))).Truncate(text.width));
            GUI.color = online ? new Color(0.55f, 0.9f, 0.55f) : Color.gray;
            text.y += 23f;
            Widgets.Label(text, state.Truncate(text.width));
            GUI.color = Color.white;
            var visit = new Rect(row.xMax - 96f, row.y + 9f, 88f, 36f);
            if (NeighborMod.Settings.IsSharing && Sharing.SharedHome() != home)
            {
                if (Widgets.ButtonText(new Rect(row.xMax - 158f, row.y + 9f, 150f, 36f), "NC_OwnChoose".Translate(), active: !Sharing.Busy)) Sharing.Choose(home);
                visit.x -= 158f;
            }
            if (Visit.Active || Find.CurrentMap == null) return false;
            TooltipHandler.TipRegion(visit, "NC_OwnVisitDesc".Translate());
            return Widgets.ButtonText(visit, "NC_Visit".Translate());
        }

        private void DrawList(Rect list)
        {
            var view = new Rect(0f, 0f, list.width - 16f, entries.Count * RowHeight);
            Action chosen = null;
            Widgets.BeginScrollView(list, ref scroll, view);
            for (int i = 0; i < entries.Count; i++)
            {
                NeighborInfo entry = entries[i];
                var row = new Rect(0f, i * RowHeight, view.width, RowHeight - 4f);
                Widgets.DrawBoxSolid(row, entry.Favorite ? new Color(1f, 0.85f, 0.4f, 0.12f) : new Color(1f, 1f, 1f, 0.05f));
                var text = new Rect(row.x + 8f, row.y + 4f, row.width - 386f, 24f);
                bool away = NeighborWorldComponent.Instance.IsAway(entry);
                if (away) GUI.color = Color.gray;
                Widgets.Label(text, entry.Title.Truncate(text.width));
                GUI.color = Color.gray;
                Widgets.Label(new Rect(text.x, text.y + 23f, text.width, 24f), entry.Line.Truncate(text.width));
                GUI.color = Color.white;
                if (Visit.Active) continue;
                // Nobody to block: this is a file that the player put into the folder.
                if (entry.Author == null && !entry.Kept && Widgets.ButtonText(new Rect(row.xMax - 88f, row.y + 9f, 80f, 36f), "NC_FileDelete".Translate()))
                    NeighborFiles.ConfirmDelete(entry);
                if (!entry.Readable) continue;

                NeighborSettlement onMap = NeighborWorldComponent.Instance.OnMap(entry.Id);
                if (onMap != null && Widgets.ButtonText(new Rect(row.xMax - 370f, row.y + 9f, 88f, 36f), "NC_WorldMap".Translate()))
                    chosen = () => CameraJumper.TryJumpAndSelect(onMap);
                if (!away && Widgets.ButtonText(new Rect(row.xMax - 276f, row.y + 9f, 88f, 36f), "NC_Visit".Translate())) chosen = () => Visit.Open(entry);
                // Favorites are added while visiting. Here they can only be removed.
                var remove = new Rect(row.xMax - 182f, row.y + 9f, 88f, 36f);
                if (entry.Kept && Widgets.ButtonText(remove, "NC_KeptDelete".Translate())) Favorites.ConfirmDelete(entry);
                else if (!entry.Kept && entry.Favorite && Widgets.ButtonText(remove, "NC_Unfollow".Translate())) Favorites.Unfollow(entry.Author);
                if (entry.Author != null && Widgets.ButtonText(new Rect(row.xMax - 88f, row.y + 9f, 80f, 36f), "NC_Hide".Translate())) Hide(entry);
            }
            Widgets.EndScrollView();
            if (chosen == null) return;
            Close();
            chosen();
        }

        private static void Hide(NeighborInfo entry)
        {
            var options = new List<FloatMenuOption>();
            if (entry.Code != null) options.Add(new FloatMenuOption("NC_CodeRemove".Translate(), () => Sharing.RemoveCode(entry.Code)));
            options.Add(new FloatMenuOption("NC_Block".Translate(), () => Sharing.ConfirmBlock(entry)));
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private void SaveMine()
        {
            Map map = Find.CurrentMap;
            if (map == null || !map.IsPlayerHome || Visit.Active)
            {
                Messages.Message("NC_NeedHome".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            try
            {
                string path = Exporter.SaveToFile(map);
                Messages.Message("NC_Saved".Translate(Path.GetFileName(path)), MessageTypeDefOf.TaskCompletion, false);
                Refresh();
            }
            catch (Exception e)
            {
                Log.Error("[NeighborColonies] Save failed: " + e);
                Messages.Message("NC_SaveFailed".Translate(), MessageTypeDefOf.RejectInput, false);
            }
        }
    }
}
