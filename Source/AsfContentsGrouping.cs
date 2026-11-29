using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace StorageOverview
{
    /// <summary>
    /// Optional add-on for Adaptive Storage Framework: its Contents / Storage group tabs list
    /// every stack on its own row. This replaces only that list: stacks of one item fold into
    /// one row with the total, rows are sorted by category with a divider per category.
    /// Header, slider, search box and the stack rows themselves are still drawn by ASF.
    /// Everything is looked up by reflection, so there is no hard dependency; if anything is
    /// missing or throws, the patch steps aside and ASF draws its own list.
    /// </summary>
    public static class AsfContentsGrouping
    {
        private const string AsfPackageId = "adaptive.storage.framework";
        private const float TopIndent = 18f;
        private const float ChildIndent = 36f;
        private const float DividerHeight = 24f;
        private const float ButtonSize = 24f;

        private static Type tabType;
        private static MethodInfo drawHeader;
        private static MethodInfo tryDrawSlider;
        private static MethodInfo drawSearchWidget;
        private static MethodInfo doThingRow;
        private static MethodInfo onDropThing;
        private static PropertyInfo rowHeightProp;
        private static PropertyInfo searchWidgetProp;
        private static PropertyInfo searchFilterProp;
        private static PropertyInfo noResultsProp;
        private static Type statListType;
        private static MethodInfo statListIndexer;

        private static bool disabled;
        private static Dictionary<ThingCategoryDef, int> categoryOrder;

        /// <summary>Items whose stacks are shown; shared by all storages, session only.</summary>
        private static readonly HashSet<ThingDef> expanded = new HashSet<ThingDef>();
        private static readonly Dictionary<object, ScrollState> scrollStates = new Dictionary<object, ScrollState>();
        private static readonly List<Entry> entries = new List<Entry>();

        private class ScrollState
        {
            public Vector2 position;
            public float height;
        }

        private struct Entry
        {
            public Thing thing;
            public int index;
            public ThingDef def;
            public ThingCategoryDef category;
            public int categoryOrder;
            public string label;
        }

        public static bool Active => tabType != null && !disabled;

        public static void TryPatch(Harmony harmony)
        {
            if (!ModsConfig.IsActive(AsfPackageId))
            {
                return;
            }
            try
            {
                tabType = AccessTools.TypeByName("AdaptiveStorage.ContentsITab");
                statListType = AccessTools.TypeByName("AdaptiveStorage.Utility.ScopedStatList");
                MethodInfo target = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "DoItemsLists");
                drawHeader = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "DrawHeader");
                tryDrawSlider = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "TryDrawSlider");
                drawSearchWidget = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "DrawSearchWidget");
                doThingRow = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "DoThingRow",
                    new[] { typeof(int), typeof(Thing), typeof(float), typeof(float), typeof(float).MakeByRefType(), typeof(Action<int>) });
                onDropThing = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "OnDropThing");
                rowHeightProp = tabType == null ? null : AccessTools.DeclaredProperty(tabType, "ThingRowHeight");
                searchWidgetProp = tabType == null ? null : AccessTools.DeclaredProperty(tabType, "QuickSearchWidget");
                searchFilterProp = searchWidgetProp == null ? null : AccessTools.Property(searchWidgetProp.PropertyType, "Filter");
                noResultsProp = searchWidgetProp == null ? null : AccessTools.Property(searchWidgetProp.PropertyType, "NoResultsMatched");
                statListIndexer = statListType == null ? null : AccessTools.Method(statListType, "get_Item");

                if (target == null || drawHeader == null || tryDrawSlider == null || drawSearchWidget == null
                    || doThingRow == null || onDropThing == null || rowHeightProp == null || searchFilterProp == null
                    || noResultsProp == null || statListType == null || statListIndexer == null
                    || searchFilterProp.PropertyType != typeof(QuickSearchFilter))
                {
                    Log.Warning("[Storage Overview] Adaptive Storage Framework changed; its Contents tab is left as it is.");
                    tabType = null;
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(AsfContentsGrouping), nameof(Prefix)));
            }
            catch (Exception e)
            {
                Log.Warning("[Storage Overview] Could not patch the Adaptive Storage Framework Contents tab: " + e);
                tabType = null;
            }
        }

        public static bool Prefix(ITab_ContentsBase __instance, Rect __0, ref float __1)
        {
            if (disabled || !StorageOverviewMod.Settings.groupAsfContents)
            {
                return true;
            }
            Rect outRect = __0;
            IList<Thing> stored = __instance.container;
            var massList = (IDisposable)Activator.CreateInstance(statListType, stored, StatDefOf.Mass);
            bool groupOpen = false;
            bool scrollOpen = false;
            try
            {
                Widgets.BeginGroup(outRect);
                groupOpen = true;
                outRect.position = Vector2.zero;

                object[] args = { outRect, __1, stored, massList };
                drawHeader.Invoke(__instance, args);
                outRect = (Rect)args[0];
                args = new object[] { outRect, args[1] };
                tryDrawSlider.Invoke(__instance, args);
                outRect = (Rect)args[0];
                args = new object[] { outRect };
                drawSearchWidget.Invoke(__instance, args);
                outRect = (Rect)args[0];

                object searchWidget = searchWidgetProp.GetValue(__instance);
                var filter = (QuickSearchFilter)searchFilterProp.GetValue(searchWidget);
                float rowHeight = (float)rowHeightProp.GetValue(__instance);

                if (!scrollStates.TryGetValue(__instance, out ScrollState state))
                {
                    state = new ScrollState();
                    scrollStates[__instance] = state;
                }
                var viewRect = new Rect(0f, 0f, outRect.width, Mathf.Max(state.height, outRect.height));
                if (state.height - 0.1f >= outRect.height)
                {
                    viewRect.width -= 16f;
                }
                Widgets.BeginScrollView(outRect, ref state.position, viewRect);
                scrollOpen = true;

                float y = 0f;
                bool anyMatch = DrawList(__instance, stored, massList, filter, viewRect.width, rowHeight,
                    state.position.y, outRect.height, ref y);
                state.height = y;
                __1 = y;
                noResultsProp.SetValue(searchWidget, !anyMatch);
            }
            catch (Exception e)
            {
                disabled = true;
                Log.Error("[Storage Overview] Grouping the Adaptive Storage Framework Contents tab failed; "
                    + "the tab falls back to its own list. " + e);
            }
            finally
            {
                if (scrollOpen)
                {
                    Widgets.EndScrollView();
                }
                if (groupOpen)
                {
                    Widgets.EndGroup();
                }
                massList.Dispose();
            }
            return false;
        }

        /// <summary>Draws dividers, item rows and stack rows; returns whether any stack matched the search.</summary>
        private static bool DrawList(ITab_ContentsBase tab, IList<Thing> stored, object massList, QuickSearchFilter filter,
            float width, float rowHeight, float scrollY, float viewHeight, ref float y)
        {
            CollectEntries(stored, filter);
            if (entries.Count == 0)
            {
                if (!AnyThing(stored))
                {
                    Widgets.NoneLabel(ref y, width);
                }
                return false;
            }

            int rowIndex = 0;
            ThingCategoryDef lastCategory = null;
            bool first = true;
            int start = 0;
            while (start < entries.Count)
            {
                int end = start + 1;
                while (end < entries.Count && entries[end].def == entries[start].def)
                {
                    end++;
                }
                Entry head = entries[start];
                if (first || head.category != lastCategory)
                {
                    if (Visible(y, DividerHeight, scrollY, viewHeight))
                    {
                        DrawDivider(head.category, width, y);
                    }
                    y += DividerHeight;
                    lastCategory = head.category;
                    first = false;
                }

                if (end - start == 1)
                {
                    DrawStackRow(tab, head, massList, TopIndent, width, rowHeight, rowIndex++, scrollY, viewHeight, ref y);
                }
                else
                {
                    bool open = expanded.Contains(head.def);
                    if (Visible(y, rowHeight, scrollY, viewHeight))
                    {
                        DrawItemRow(tab, start, end, massList, width, rowHeight, rowIndex, open, y);
                    }
                    rowIndex++;
                    y += rowHeight;
                    if (open)
                    {
                        for (int i = start; i < end; i++)
                        {
                            DrawStackRow(tab, entries[i], massList, ChildIndent, width, rowHeight, rowIndex++, scrollY, viewHeight, ref y);
                        }
                    }
                }
                start = end;
            }
            entries.Clear();
            return true;
        }

        private static void CollectEntries(IList<Thing> stored, QuickSearchFilter filter)
        {
            entries.Clear();
            for (int i = 0; i < stored.Count; i++)
            {
                Thing thing = stored[i];
                if (thing == null)
                {
                    continue;
                }
                Thing inner = thing.GetInnerIfMinified() ?? thing;
                ThingDef def = inner.def;
                if (!filter.Matches(def))
                {
                    continue;
                }
                ThingCategoryDef category = def.FirstThingCategory;
                entries.Add(new Entry
                {
                    thing = thing,
                    index = i,
                    def = def,
                    category = category,
                    categoryOrder = CategoryOrder(category),
                    label = inner.LabelNoCount ?? "",
                });
            }
            entries.Sort(CompareEntries);
        }

        private static int CompareEntries(Entry a, Entry b)
        {
            int result = a.categoryOrder.CompareTo(b.categoryOrder);
            if (result != 0)
            {
                return result;
            }
            if (a.def != b.def)
            {
                result = string.Compare(a.def.label, b.def.label, StringComparison.OrdinalIgnoreCase);
                return result != 0 ? result : a.def.shortHash.CompareTo(b.def.shortHash);
            }
            result = string.Compare(a.label, b.label, StringComparison.OrdinalIgnoreCase);
            if (result == 0)
            {
                result = a.thing.stackCount.CompareTo(b.thing.stackCount);
            }
            return result != 0 ? result : a.index.CompareTo(b.index);
        }

        /// <summary>Position of the category in the vanilla storage tree; uncategorized items go last.</summary>
        private static int CategoryOrder(ThingCategoryDef category)
        {
            if (categoryOrder == null)
            {
                categoryOrder = new Dictionary<ThingCategoryDef, int>();
                AddCategory(ThingCategoryNodeDatabase.RootNode?.catDef);
            }
            if (category == null)
            {
                return int.MaxValue;
            }
            return categoryOrder.TryGetValue(category, out int order) ? order : int.MaxValue - 1;
        }

        private static void AddCategory(ThingCategoryDef category)
        {
            if (category == null || categoryOrder.ContainsKey(category))
            {
                return;
            }
            categoryOrder[category] = categoryOrder.Count;
            foreach (ThingCategoryDef child in category.childCategories)
            {
                AddCategory(child);
            }
        }

        private static bool AnyThing(IList<Thing> stored)
        {
            for (int i = 0; i < stored.Count; i++)
            {
                if (stored[i] != null)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool Visible(float y, float height, float scrollY, float viewHeight)
            => y + height >= scrollY && y <= scrollY + viewHeight;

        private static void DrawDivider(ThingCategoryDef category, float width, float y)
        {
            string label = category != null ? (string)category.LabelCap : "StorageOverview_Uncategorized".Translate().ToString();
            GameFont oldFont = Text.Font;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.gray;
            float labelWidth = Text.CalcSize(label).x;
            var labelRect = new Rect(4f, y + 4f, labelWidth + 2f, DividerHeight - 4f);
            Widgets.Label(labelRect, label);
            float lineY = labelRect.center.y;
            if (labelRect.xMax + 6f < width)
            {
                Widgets.DrawLineHorizontal(labelRect.xMax + 6f, lineY, width - labelRect.xMax - 6f);
            }
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = oldFont;
        }

        /// <summary>One foldable row standing for all stacks of entries[start..end).</summary>
        private static void DrawItemRow(ITab_ContentsBase tab, int start, int end, object massList, float width,
            float rowHeight, int rowIndex, bool open, float y)
        {
            Entry head = entries[start];
            int total = 0;
            float mass = 0f;
            for (int i = start; i < end; i++)
            {
                total += entries[i].thing.stackCount;
                mass += (float)statListIndexer.Invoke(massList, new object[] { entries[i].index });
            }

            var rowRect = new Rect(0f, y, width, rowHeight);
            if ((rowIndex & 1) == 0)
            {
                Widgets.DrawAltRect(rowRect);
            }

            // Same right-hand columns as ASF's stack rows so the numbers line up.
            float right = width;
            if (tab.canRemoveThings)
            {
                right -= ButtonSize * 2f;
            }
            right -= ButtonSize;
            Widgets.InfoCardButton(right, y, head.def);
            right -= ButtonSize;
            right -= CaravanThingsTabUtility.MassColumnWidth;
            var massRect = new Rect(right, y, CaravanThingsTabUtility.MassColumnWidth, rowHeight);
            // Same look as the private CaravanThingsTabUtility.DrawMass(float, Rect) that ASF's rows use.
            GUI.color = TransferableOneWayWidget.ItemMassColor;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            Widgets.Label(massRect, mass.ToStringMass());
            Text.WordWrap = true;
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            var clickRect = new Rect(0f, y, right, rowHeight);
            bool over = Mouse.IsOver(clickRect);
            if (over)
            {
                GUI.color = ITab_Pawn_Gear.HighlightColor;
                GUI.DrawTexture(clickRect, TexUI.HighlightTex);
                GUI.color = Color.white;
            }

            var arrowRect = new Rect(1f, y + (rowHeight - 16f) / 2f, 16f, 16f);
            GUI.DrawTexture(arrowRect, open ? TexButton.Collapse : TexButton.Reveal);
            Widgets.ThingIcon(new Rect(TopIndent + 4f, y + (rowHeight - 28f) / 2f, 28f, 28f), head.thing);

            string stacks = "StorageOverview_StackCount".Translate(end - start);
            string label = head.def.LabelCap + " x" + total.ToStringCached();
            var labelRect = new Rect(TopIndent + 36f, y, right - TopIndent - 40f, rowHeight);
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            GUI.color = ITab_Pawn_Gear.ThingLabelColor;
            // Long names would run into the mass column: drop the stack count first, then truncate.
            string shown = Text.CalcSize(label + "  " + stacks).x <= labelRect.width
                ? label + "  " + stacks.Colorize(Color.gray)
                : label.Truncate(labelRect.width);
            Widgets.Label(labelRect, shown);
            GUI.color = Color.white;
            Text.WordWrap = true;
            Text.Anchor = TextAnchor.UpperLeft;
            TooltipHandler.TipRegion(clickRect, label + "  " + stacks);

            if (over)
            {
                for (int i = start; i < end; i++)
                {
                    TargetHighlighter.Highlight(entries[i].thing);
                }
            }
            if (Widgets.ButtonInvisible(clickRect))
            {
                if (open)
                {
                    expanded.Remove(head.def);
                    SoundDefOf.TabClose.PlayOneShotOnCamera();
                }
                else
                {
                    expanded.Add(head.def);
                    SoundDefOf.TabOpen.PlayOneShotOnCamera();
                }
            }
        }

        /// <summary>One stack, drawn by ASF itself inside an indented group.</summary>
        private static void DrawStackRow(ITab_ContentsBase tab, Entry entry, object massList, float indent, float width,
            float rowHeight, int rowIndex, float scrollY, float viewHeight, ref float y)
        {
            if (Visible(y, rowHeight, scrollY, viewHeight))
            {
                float mass = (float)statListIndexer.Invoke(massList, new object[] { entry.index });
                Thing thing = entry.thing;
                Action<int> discard = count => onDropThing.Invoke(tab, new object[] { thing, count });
                Widgets.BeginGroup(new Rect(indent, y, width - indent, rowHeight));
                try
                {
                    doThingRow.Invoke(tab, new object[] { rowIndex, thing, mass, width - indent, 0f, discard });
                }
                finally
                {
                    Widgets.EndGroup();
                }
            }
            y += rowHeight;
        }
    }
}
