using System;
using System.Linq;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private enum MapMode { Farm, Devices, Area, Pipes, Gas, Air, Power, Heat }

    private static MapMode? ResourceOverlay(ResourceKey key)
    {
        if (key.Unit == FlowUnit.Kilojoules) return MapMode.Power;
        if (key.Unit is FlowUnit.Kilocalories or FlowUnit.PlantGrowth) return MapMode.Farm;
        var element = ElementLoader.FindElementByTag(new Tag(key.Id));
        if (element == null) return null;
        if (element.IsLiquid) return MapMode.Pipes;
        if (element.IsGas) return element.HasTag(GameTags.Breathable) ? MapMode.Air : MapMode.Gas;
        return null;
    }
    private static string MapLabel(MapMode mode) => mode switch
    {
        MapMode.Area => Tr("查区域", "Area"),
        MapMode.Devices => Tr("框选设备", "Inspect machines"),
        MapMode.Gas => Tr("气管概览", "Ventilation"),
        MapMode.Pipes => Tr("水管概览", "Plumbing"),
        MapMode.Air => Tr("氧气概览", "Oxygen"),
        MapMode.Power => Tr("电力概览", "Power"),
        MapMode.Heat => Tr("温度概览", "Temperature"),
        _ => Tr("框选农田", "Inspect crops")
    };

    private static MapMode RelevantView(Advice a) => a.Kind switch
    {
        Issue.Filter or Issue.Dry or Issue.Feed => MapMode.Pipes,
        Issue.Power => MapMode.Power,
        Issue.Food or Issue.Rations => MapMode.Farm,
        _ => MapMode.Air
    };

    private bool CanSurvey => PlayerController.Instance != null && PlayerController.Instance.IsUsingDefaultTool() &&
        OverlayScreen.Instance != null && ClusterManager.Instance?.activeWorldId == worldId;

    private void OfferMap(KButton button)
    {
        button.isInteractable = CanSurvey;
        if (!CanSurvey) Tip(button,
            Tr("请先退出当前工具并切回这个星球。", "Exit the current tool and switch to this world first."));
    }

    private void StartSurvey(MapMode mode, BuildingComplete focus = null, ResourceKey? resource = null, BuildingComplete[] group = null)
    {
        if (!CanSurvey) return;
        var pc = PlayerController.Instance;
        var root = new GameObject("ResourceSurvey");
        root.SetActive(false);
        root.transform.SetParent(pc.transform, false);
        var survey = root.AddComponent<SurveyTool>();
        var sites = group ?? (focus == null ? Array.Empty<BuildingComplete>() :
            new[] { focus }.Concat(waterLinks.GetValueOrDefault(focus) ?? Array.Empty<BuildingComplete>()).ToArray());
        survey.Configure(mode, world, font, sites, resource);
        Deactivate();
        pc.ActivateTool(survey);
    }

    // Only reads visible cells. Never delegate input to a tool that issues orders.
    private sealed partial class SurveyTool : InterfaceTool
    {
        private int world;
        private WorldReport report;
        private ResourceKey? filter;
        private bool CanDrag => mode is MapMode.Farm or MapMode.Devices or MapMode.Area;
        private MapMode mode;
        private TMP_FontAsset font;
        private RectTransform hud, box, bar, marker;
        private BuildingComplete[] sites;
        private Vector2I start, end;
        private bool dragging, hasArea, ownsOverlay;
        private HashedString original, applied;
        private int index;
        private Growing[] plants = Array.Empty<Growing>();
        private float next;

        internal void Configure(MapMode requested, WorldReport snapshot, TMP_FontAsset nativeFont, BuildingComplete[] targets, ResourceKey? resource)
        {
            report = snapshot;
            world = snapshot.Id;
            filter = resource;
            mode = requested;
            font = nativeFont;
            sites = targets;
        }

        protected override void OnActivateTool()
        {
            base.OnActivateTool();
            original = OverlayScreen.Instance.mode;
            hud = Rect("SurveyHUD", GameScreenManager.Instance.ssOverlayCanvas.transform, Vector2.zero, Vector2.one);
            box = Rect("SurveyArea", hud, Vector2.zero, Vector2.zero);
            var fill = box.gameObject.AddComponent<Image>();
            fill.raycastTarget = false;
            fill.color = new Color(0.16f, 0.89f, 0.89f, 0.16f);
            foreach (var (min, max) in new[] { (Vector2.zero, Vector2.up), (Vector2.right, Vector2.one),
                (Vector2.zero, Vector2.right), (Vector2.up, Vector2.one) })
            {
                var edge = Rect("Border", box, min, max);
                edge.sizeDelta = min.x == max.x ? new Vector2(2, 0) : new Vector2(0, 2);
                var image = edge.gameObject.AddComponent<Image>();
                image.color = new Color(0.4f, 1, 1);
                image.raycastTarget = false;
            }
            box.gameObject.SetActive(false);
            marker = Instantiate(box, hud, false);
            marker.name = "CurrentTarget";
            foreach (var border in marker.GetComponentsInChildren<Image>(true))
                border.color = border.transform == marker ? new Color(1, 0.77f, 0.15f, 0.16f) : new Color(1, 0.84f, 0.25f);
            bar = Rect("SurveyControls", hud, new Vector2(0.5f, 1), new Vector2(0.5f, 1));
            bar.pivot = new Vector2(0.5f, 1);
            bar.gameObject.AddComponent<Image>().color = ToolbarColor;
            if (!CanDrag) SetOverlay(mode);
            if (filter.HasValue || mode == MapMode.Devices && sites.Length > 0)
            {
                hasArea = true;
                ReadSelection(true);
                if (mode == MapMode.Devices && sites.Length > 0) FocusMachine();
            }
            else DrawControls();
        }

        private void SetOverlay(MapMode choice)
        {
            var screen = OverlayScreen.Instance;
            var target = choice switch
            {
                MapMode.Pipes => OverlayModes.LiquidConduits.ID,
                MapMode.Gas => OverlayModes.GasConduits.ID,
                MapMode.Power => OverlayModes.Power.ID,
                MapMode.Air => OverlayModes.Oxygen.ID,
                _ => OverlayModes.Temperature.ID
            };
            if (screen.mode == target) return;
            if (!ownsOverlay || screen.mode != applied) original = screen.mode;
            screen.ToggleOverlay(target, true);
            applied = target;
            ownsOverlay = screen.mode == target;
        }

        protected override void OnDeactivateTool(InterfaceTool replacement)
        {
            if (hud != null) { hud.gameObject.SetActive(false); Destroy(hud.gameObject); }
            var screen = OverlayScreen.Instance;
            if (ownsOverlay && screen != null && screen.mode == applied && original != applied)
                screen.ToggleOverlay(original, false);
            base.OnDeactivateTool(replacement);
            Destroy(gameObject);
        }

        private void Exit()
        {
            var pc = PlayerController.Instance;
            if (pc != null && pc.ActiveTool == this && SelectTool.Instance != null)
                pc.ActivateTool(SelectTool.Instance);
        }

        public override void OnKeyDown(KButtonEvent input)
        {
            if (input.TryConsume(Action.Escape)) Exit();
        }

        public override void OnRightClickDown(Vector3 position, KButtonEvent input)
        {
            if (input != null) input.Consumed = true;
            Exit();
        }

        private bool Here(int cell) => Grid.IsValidCellInWorld(cell, world) && Grid.IsVisible(cell);
        public override void OnLeftClickDown(Vector3 position)
        {
            if (!CanDrag || !Grid.IsValidCellInWorld(Grid.PosToCell(position), world)) return;
            chain = null;
            if (mode == MapMode.Devices) sites = Array.Empty<BuildingComplete>();
            SelectRoom(-1);
            start = end = Grid.PosToXY(position);
            dragging = true;
            hasArea = false;
            bounded = true;
            box.gameObject.SetActive(true);
            DrawControls();
        }

        public override void OnMouseMove(Vector3 position)
        {
            if (dragging && Grid.IsValidCellInWorld(Grid.PosToCell(position), world))
                end = Grid.PosToXY(position);
        }

        private RectInt Area => room?.Bounds ?? new RectInt(Math.Min(start.x, end.x), Math.Min(start.y, end.y),
            Math.Abs(start.x - end.x) + 1, Math.Abs(start.y - end.y) + 1);

        public override void OnLeftClickUp(Vector3 position)
        {
            if (!dragging) return;
            OnMouseMove(position);
            dragging = false;
            hasArea = true;
            if (mode == MapMode.Area && start.x == end.x && start.y == end.y)
                SelectRoom(Grid.XYToCell(start.x,start.y));
            index = 0;
            ReadSelection(true);
        }

        public override void OnFocus(bool focus)
        {
            base.OnFocus(focus);
            if (!focus && dragging)
            {
                dragging = false;
                box.gameObject.SetActive(false);
                DrawControls();
            }
        }

        private static int Condition(Growing plant) => plant.GetComponent<WiltCondition>()?.IsWilting() == true ? 0 :
            plant.IsGrown() ? 1 : !plant.IsGrowing() ? 2 : 3;

        private void ReadSelection(bool reset = false)
        {
            if (!reset && roomOrigin >= 0) SelectRoom(roomOrigin);
            if (mode == MapMode.Area)
            {
                survey = new AreaReading(Area, world, room);
                next = Time.unscaledTime + 3;
                DrawControls();
                return;
            }
            if (mode == MapMode.Devices)
            {
                ReadEquipment(reset);
                return;
            }
            if (reset) plants = Array.Empty<Growing>();
            var area = Area;
            var previous = plants.ElementAtOrDefault(index);
            plants = SceneInventoryIndex.Plants.Where(p =>
            {
                int cell = Grid.PosToCell(p);
                if (!Here(cell)) return false;
                if (room != null) return room.Cells.Contains(cell);
                var xy = Grid.CellToXY(cell);
                return area.Contains(new Vector2Int(xy.x, xy.y));
            }).OrderBy(Condition).ThenBy(p => Grid.PosToCell(p)).ToArray();
            index = Math.Max(0, Array.IndexOf(plants, previous));
            next = Time.unscaledTime + 3;
            DrawControls();
        }

        private void Text(RectTransform row, string value, float width)
        {
            var label = FitText(CreateLabel(row, value, 15, TextAlignmentOptions.MidlineLeft, HeaderTextColor, font), 11);
            label.margin = new Vector4(10, 0, 5, 0);
            label.rectTransform.anchorMax = new Vector2(width, 1);
        }
        private KButton Button(RectTransform row, string id, string label, float x, float end, System.Action click)
        {
            var b = MakeNativeButton(row, Rgb(0x454d63), click, id);
            var rect = (RectTransform)b.transform;
            Place(rect, new Vector2(x, 0), new Vector2(end, 1));
            rect.offsetMin = new Vector2(2, 3);
            rect.offsetMax = new Vector2(-2, -3);
            FitText(CreateLabel(rect, label, 14, TextAlignmentOptions.Center, HeaderTextColor, font));
            return b;
        }

        private void DrawControls()
        {
            DrawSurvey();
            if (survey == null || mode == MapMode.Area || chain != null || !hasArea) return;
            float offset = bar.sizeDelta.y;
            bar.sizeDelta += new Vector2(0,32);
            var row = TopBand("AreaReturnRow",bar,32,offset);
            Button(row,"AreaReturn",Tr("‹  返回同一区域","‹  Back to area"),0,1,() =>
            {
                mode = MapMode.Area;
                index = 0;
                ReadSelection(true);
            });
        }

        private void DrawSurvey()
        {
            Clear(bar, true);
            // Leave the native overlay toolbar and the legend clear on small canvases.
            bar.anchoredPosition = new Vector2(0, hud.rect.width < 1500 ? -102 : -65);
            bar.sizeDelta = new Vector2(Mathf.Clamp(hud.rect.width - 700, chain != null ? 394 : 338, 540), hasArea ? 104 : 38);
            var header = TopBand("MapAction", bar, 37);
            Button(header, "SurveyExit", Tr("退出", "Done"), 0.83f, 0.995f, Exit);
            if (mode == MapMode.Devices)
            {
                if (chain != null) DrawChain(header);
                else DrawEquipment(header);
                return;
            }
            if (mode == MapMode.Area)
            {
                DrawArea(header);
                return;
            }
            if (sites.Length > 0)
            {
                var site = sites[index];
                Text(header, MapLabel(mode) + " · " + (site != null ? SiteName(site) : Tr("已拆除", "Removed")), 0.53f);
                Button(header, "LookAt", Tr("定位", "Locate"), 0.53f, sites.Length > 1 ? 0.68f : 0.83f, () =>
                {
                    if (site != null && Here(Grid.PosToCell(site)))
                        CameraController.Instance.CameraGoTo(site.transform.position, 10f, true);
                });
                if (sites.Length > 1) Button(header, "NextSite", Tr("下一台", "Next"), 0.68f, 0.83f, () =>
                {
                    index = (index + 1) % sites.Length;
                    DrawControls();
                });
                return;
            }
            if (!hasArea)
            {
                Text(header, mode == MapMode.Farm ? Tr("拖框检查植株 · 只读，右键或 Esc 退出", "Drag to inspect plants · Right-click or Esc to exit") :
                    MapLabel(mode) + Tr(" · 右键或 Esc 返回原概览", " · Right-click or Esc to return"), 0.82f);
                return;
            }
            int wilt = plants.Count(p => Condition(p) == 0), ripe = plants.Count(p => Condition(p) == 1);
            Text(header, Tr($"{Scope} {plants.Length} 株  ·  萎蔫 {wilt}  ·  成熟 {ripe}  ·  可重新框选",
                $"{plants.Length} plants  ·  {wilt} wilted  ·  {ripe} mature  ·  Drag again"), 0.83f);
            var info = TopBand("Plant", bar, 30, 36);
            if (plants.Length == 0)
            {
                Text(info, Tr("没找到可检查的植株。试着把根部也框进去。", "No visible plants. Include the roots in the selection."), 1);
                Text(TopBand("Hint", bar, 30, 68), Tr("只检查当前星球已探索的格子。", "Only explored tiles on this world are checked."), 1);
                return;
            }
            var plant = plants[index];
            var xy = Grid.CellToXY(Grid.PosToCell(plant));
            var cause = Condition(plant) switch
            {
                0 => Tr("萎蔫 · ", "Wilted · ") + plant.GetComponent<WiltCondition>().WiltCausesString(),
                1 => Tr("已成熟，查看收获设置", "Mature. Check harvest settings."),
                2 => Tr("未见生长，查看植株状态", "No growth observed. Check status."),
                _ => Tr("正在生长", "Growing")
            };
            Text(info, $"{PrefabName(plant.PrefabID())}  ({xy.x}, {xy.y})  ·  {cause.Replace('\n', ' ')}", 1);
            var conditions = new List<WiltCondition.Condition>();
            plant.GetComponent<WiltCondition>()?.CurrentWiltSources(conditions);
            bool thirsty = conditions.Contains(WiltCondition.Condition.Irrigation);
            string hint = thirsty ? Tr("查看植株需要哪种液体，再沿水管检查供应。", "Check required liquid and follow the supply pipe.") :
                conditions.Contains(WiltCondition.Condition.Fertilized) ? Tr("先看植株需要哪种肥料，再检查配送。", "Check the required fertilizer and delivery.") :
                conditions.Contains(WiltCondition.Condition.Temperature) ? Tr("比较这株和附近正常植株的温度。", "Compare temperatures with a nearby healthy plant.") :
                Tr("点定位查看植株条件。只检查框内已探索的根部。", "Locate to inspect. Counts visible roots inside the box.");
            bar.sizeDelta += new Vector2(0, 26);
            Text(TopBand("Hint", bar, 26, 66), hint, 1);
            var row = TopBand("Actions", bar, 36, 92);
            if (plants.Length > 1) Button(row, "SurveyNext", Tr($"换一株  {index+1}/{plants.Length}", $"Next  {index+1}/{plants.Length}"), 0.01f, 0.33f, () =>
            {
                index = (index + 1) % plants.Length;
                ReadSelection();
            });
            else Button(row, "SurveyPipes", MapLabel(MapMode.Pipes), 0.01f, 0.33f, () => SetOverlay(MapMode.Pipes));
            Button(row, "SurveyLocate", Tr("定位植株", "Locate"), 0.33f, 0.65f, () =>
            {
                if (plant == null || !Here(Grid.PosToCell(plant))) { ReadSelection(); return; }
                if (!plant.TryGetComponent<KSelectable>(out var target)) return;
                Exit();
                SelectTool.Instance.SelectAndFocus(plant.transform.position, target);
            });
            Button(row, "SurveyHeat", MapLabel(MapMode.Heat), 0.65f, 0.99f, () => SetOverlay(MapMode.Heat));
        }

        public override void LateUpdate()
        {
            if (hud == null || ClusterManager.Instance == null || ClusterManager.Instance.activeWorldId != world)
            {
                Exit();
                return;
            }
            if (ownsOverlay && OverlayScreen.Instance.mode != applied)
            {
                ownsOverlay = false;
                if (!CanDrag) { Exit(); return; }
            }
            if (!hasArea && !dragging && sites.Length == 0) { marker.gameObject.SetActive(false); return; }
            if (hasArea && Time.unscaledTime >= next && !SpeedControlScreen.Instance.IsPaused &&
                UnityEngine.EventSystems.EventSystem.current?.currentInputModule?.input?.GetMouseButton(0) != true)
                ReadSelection();
            var cam = Camera.main;
            if (cam == null) return;
            var area = Area;
            Vector2 Anchor(int x, int y)
            {
                Vector3 p = cam.WorldToViewportPoint(new Vector3(x, y, 0));
                return new Vector2(p.x, p.y);
            }
            if (sites.Length == 0) Place(contour ?? box, Anchor(area.xMin, area.yMin), Anchor(area.xMax, area.yMax));
            KMonoBehaviour target = mode == MapMode.Devices ? (chain?.Current ?? machines.ElementAtOrDefault(index)) :
                hasArea && mode == MapMode.Farm ? plants.ElementAtOrDefault(index) : sites.ElementAtOrDefault(index);
            bool highlight = !dragging && target != null && Here(Grid.PosToCell(target));
            marker.gameObject.SetActive(highlight);
            if (highlight && target is BuildingComplete building)
            {
                var footprint = building.GetExtents();
                Place(marker, Anchor(footprint.x, footprint.y), Anchor(footprint.x + footprint.width, footprint.y + footprint.height));
            }
            else if (highlight)
            {
                var xy = Grid.CellToXY(Grid.PosToCell(target));
                Place(marker, Anchor(xy.x, xy.y), Anchor(xy.x + 1, xy.y + 1));
            }
        }
    }
}
