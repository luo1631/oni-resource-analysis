using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed class AreaReading
{
    internal readonly int Visible, Gas, Breathable, Vacuum, Liquid, Solid, Thermal;
    internal readonly float Low = float.PositiveInfinity, High = float.NegativeInfinity;
    internal readonly float MinGas = float.PositiveInfinity, MaxGas;
    internal readonly Dictionary<SimHashes,double> Gases = new(), Liquids = new();

    private static IEnumerable<int> Rectangle(RectInt bounds)
    {
        for (int y = Math.Max(0,bounds.yMin); y < Math.Min(bounds.yMax, Grid.HeightInCells); y++)
            for (int x = Math.Max(0,bounds.xMin); x < Math.Min(bounds.xMax, Grid.WidthInCells); x++)
                yield return Grid.XYToCell(x,y);
    }

    internal AreaReading(RectInt bounds, int world, SurveyRoom room = null)
    {
        foreach (int c in room?.Cells ?? Rectangle(bounds))
        {
            if (!Grid.IsValidCellInWorld(c,world) || !Grid.IsVisible(c) || Grid.Element[c] is not { } e) continue;
            Visible++;
            float mass = Grid.Mass[c];
            if (!(mass > 0) || !float.IsFinite(mass)) { Vacuum++; continue; }
            float temp = Grid.Temperature[c];
            if (float.IsFinite(temp) && temp > 0)
            {
                Thermal++;
                Low = Math.Min(Low, temp);
                High = Math.Max(High, temp);
            }
            if (e.IsGas)
            {
                Gas++;
                if (e.HasTag(GameTags.Breathable)) Breathable++;
                MinGas = Math.Min(mass, MinGas);
                MaxGas = Math.Max(mass, MaxGas);
                Gases[e.id] = Gases.GetValueOrDefault(e.id) + mass;
            }
            else if (e.IsLiquid)
            {
                Liquid++;
                Liquids[e.id] = Liquids.GetValueOrDefault(e.id) + mass;
            }
            else Solid++;
        }
    }
}

internal sealed partial class ResourcePlanningPanel
{
    private sealed partial class SurveyTool
    {
        private AreaReading survey;
        private SurveyRoom room;
        private RectTransform contour;
        private int roomOrigin = -1;
        private HashSet<int> spareCells;
        private string Scope => room == null ? Tr("框内", "Area") :
            room.Classified ? Tr("房间", "Room") : Tr("连通区", "Connected");

        private void SelectRoom(int cell)
        {
            roomOrigin = cell;
            var selected = cell >= 0 ? SurveyRoom.At(cell, world, spareCells) : null;
            if (selected != null && room != null && room.Classified == selected.Classified &&
                room.Cells.SetEquals(selected.Cells))
            {
                spareCells = selected.Cells;
                return;
            }
            spareCells = room?.Cells;
            room = selected;
            if (contour != null)
            {
                contour.gameObject.SetActive(false);
                Destroy(contour.gameObject);
                contour = null;
            }
            box.gameObject.SetActive(room == null && (hasArea || dragging) && sites.Length == 0);
            if (room == null) return;
            contour = Rect("RoomOutline", hud, Vector2.zero, Vector2.one);
            contour.SetAsFirstSibling();
            RoomOutline layer = null;
            foreach (var edge in room.Edges())
            {
                // Stay below the canvas mesh limit even for fragmented open spaces.
                if (layer == null || layer.Edges.Count >= 15000)
                {
                    layer = Rect("Edges",contour,Vector2.zero,Vector2.one).gameObject.AddComponent<RoomOutline>();
                    layer.raycastTarget = false;
                    layer.color = new Color(0.16f,0.89f,0.89f,1);
                }
                layer.Edges.Add(edge);
            }
        }
        private void DrawArea(RectTransform header)
        {
            if (!hasArea || survey == null)
            {
                Text(header, Tr("单击选房间 · 拖动框选 · 右键或 Esc 退出", "Click room · Drag box · Esc to exit"), 0.83f);
                return;
            }
            var a = survey;
            bar.sizeDelta = new Vector2(bar.sizeDelta.x, 190);
            Text(header, (room == null ? "" : Scope + " · ") + Tr($"已探索 {a.Visible} 格 · 气体 {a.Gas} · 真空 {a.Vacuum} · 液体 {a.Liquid}",
                $"Visible {a.Visible} · Gas {a.Gas} · Vacuum {a.Vacuum} · Liquid {a.Liquid}"), 0.83f);
            string Contents(Dictionary<SimHashes,double> items)
            {
                var top = items.OrderByDescending(p => p.Value).Take(2)
                    .Select(p => GameText.Label(p.Key.CreateTag().ToString()) + $" {p.Value:#,##0.###} kg");
                return string.Join("  ·  ", top) + (items.Count > 2 ? Tr($" 等 {items.Count} 种", $" ({items.Count} types)") : "");
            }
            void Line(int i, string s) => Text(TopBand("AreaLine" + i, bar, 23, 34 + i * 23),s,1);
            string GasMass(float kg) => kg < 0.0001f ? "<0.1" : (kg*1000).ToString("0.#");
            Line(0, a.Gas > 0 ? Tr($"可呼吸气体 {a.Breathable}/{a.Gas} 格 · 气压 {GasMass(a.MinGas)}–{GasMass(a.MaxGas)} g/格",
                $"Breathable gas {a.Breathable}/{a.Gas} · {GasMass(a.MinGas)}–{GasMass(a.MaxGas)} g/cell") :
                Tr("已探索格内未见气体", "No gas in visible cells"));
            Line(1, a.Gas > 0 ? Tr("气体 · ", "Gas · ") + Contents(a.Gases) : Tr("请检查选区是否覆盖活动空间", "Include occupied spaces."));
            Line(2, a.Liquid > 0 ? Tr("液体 · ", "Liquid · ") + Contents(a.Liquids) : Tr("已探索格内未见积液", "No liquid in visible cells"));
            Line(3, a.Thermal > 0 ? Tr($"非真空格温度 {a.Low-273.15:0.#}–{a.High-273.15:0.#} °C · 含固体 {a.Solid} 格",
                $"Non-vacuum {a.Low-273.15:0.#}–{a.High-273.15:0.#} °C · {a.Solid} solids") : Tr("没有有效温度读数", "No temperature readings"));
            Line(4, a.Visible == 0 ? Tr("请在已探索区域重新框选。", "Select an explored area.") :
                roomOrigin >= 0 && room == null ? Tr("此处没有可选空间，已查看单格。请点室内空地或拖框。", "One tile only. Click inside a room or drag.") :
                room is { Classified:false } ? Tr("仅计相连的已探索空间。可拖框缩小范围。", "Connected visible space. Drag to narrow.") :
                Tr("气体种类不能保证能呼吸。用氧气概览检查床边和工作区。", "Gas type alone is insufficient. Check beds and workplaces."));
            var row = TopBand("AreaActions",bar,36,151);
            Button(row,"AreaAir",MapLabel(MapMode.Air),0,0.25f,()=>SetOverlay(MapMode.Air));
            Button(row,"AreaHeat",MapLabel(MapMode.Heat),0.25f,0.5f,()=>SetOverlay(MapMode.Heat));
            void Inspect(MapMode target)
            {
                mode = target;
                index = 0;
                bounded = true;
                ReadSelection(true);
            }
            Button(row,"AreaDevices",Tr("查设备","Machines"),0.5f,0.75f,()=>Inspect(MapMode.Devices));
            Button(row,"AreaCrops",Tr("查作物","Crops"),0.75f,1,()=>Inspect(MapMode.Farm));
        }
    }
}
