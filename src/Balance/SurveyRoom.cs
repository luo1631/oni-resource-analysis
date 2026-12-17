using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace OniResourceBalance;

// The game partitions rooms at doors, including open doors. Only visit explored
// neighbours, so a hidden tunnel cannot join two apparent rooms in the result.
internal sealed class SurveyRoom
{
    internal readonly HashSet<int> Cells;
    internal readonly RectInt Bounds;
    internal readonly bool Classified;
    internal readonly int Origin;

    internal static SurveyRoom At(int cell, int world, HashSet<int> reuse = null)
    {
        if (!Grid.IsValidCellInWorld(cell, world) || !Grid.IsVisible(cell)) return null;
        var prober = Game.Instance?.roomProber;
        if (prober == null) return null;
        var cavity = prober.GetCavityForCell(cell);
        if (cavity == null && (Grid.Solid[cell] || Grid.HasDoor[cell])) return null;
        bool Inside(int candidate) => Grid.IsValidCellInWorld(candidate, world) && Grid.IsVisible(candidate) &&
            (cavity != null || !(Grid.Solid[candidate] || Grid.HasDoor[candidate])) &&
            ReferenceEquals(cavity, prober.GetCavityForCell(candidate));
        return new SurveyRoom(cell, cavity?.room != null, Inside, reuse);
    }

    private SurveyRoom(int cell, bool classified, System.Func<int,bool> inside, HashSet<int> reuse)
    {
        Cells = reuse ?? new();
        Cells.Clear();
        Origin = cell;
        Classified = classified;
        var xy = Grid.CellToXY(cell);
        int left = xy.x, right = xy.x, bottom = xy.y, top = xy.y;
        var queue = new Queue<int>();
        void Visit(int c)
        {
            if (Cells.Contains(c) || !inside(c)) return;
            Cells.Add(c);
            queue.Enqueue(c);
        }
        Visit(cell);
        while (queue.TryDequeue(out int c))
        {
            var p = Grid.CellToXY(c);
            left = Mathf.Min(left,p.x);
            right = Mathf.Max(right,p.x);
            bottom = Mathf.Min(bottom,p.y);
            top = Mathf.Max(top,p.y);
            if (p.x > 0) Visit(c - 1);
            if (p.x + 1 < Grid.WidthInCells) Visit(c + 1);
            if (p.y > 0) Visit(c - Grid.WidthInCells);
            if (p.y + 1 < Grid.HeightInCells) Visit(c + Grid.WidthInCells);
        }
        Bounds = new RectInt(left, bottom, right-left+1, top-bottom+1);
    }

    // Merge collinear edges before drawing. Holes and concave walls keep their boundaries.
    internal IEnumerable<(Vector2 A, Vector2 B)> Edges()
    {
        bool Has(int x, int y) => Bounds.Contains(new Vector2Int(x,y)) && Cells.Contains(Grid.XYToCell(x,y));
        Vector2 Local(int x,int y) => new((x-Bounds.xMin)/(float)Bounds.width, (y-Bounds.yMin)/(float)Bounds.height);
        foreach (var c in Cells)
        {
            var p = Grid.CellToXY(c);
            int x = p.x, y = p.y;
            if (!Has(x-1,y))
            {
                int end = x+1;
                while (Has(end,y)) end++;
                yield return (Local(x,y), Local(end,y+1));
            }
            for (int d = -1; d <= 1; d += 2)
            {
                if (!Has(x, y+d) && (!Has(x-1,y) || Has(x-1,y+d)))
                {
                    int end = x+1, row = d < 0 ? y : y+1;
                    while (Has(end,y) && !Has(end,y+d)) end++;
                    yield return (Local(x,row), Local(end,row));
                }
                if (!Has(x+d,y) && (!Has(x,y-1) || Has(x+d,y-1)))
                {
                    int end = y+1, col = d < 0 ? x : x+1;
                    while (Has(x,end) && !Has(x+d,end)) end++;
                    yield return (Local(col,y), Local(col,end));
                }
            }
        }
    }
}

internal sealed class RoomOutline : MaskableGraphic
{
    internal readonly List<(Vector2 A,Vector2 B)> Edges = new();
    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        var r = rectTransform.rect;
        foreach (var edge in Edges)
        {
            Vector2 a = r.min + Vector2.Scale(edge.A, r.size);
            Vector2 b = r.min + Vector2.Scale(edge.B, r.size);
            bool fill = edge.A.x != edge.B.x && edge.A.y != edge.B.y;
            Color tint = color;
            if (fill) tint.a = 0.065f;
            var min = fill ? a : a - Vector2.one;
            var max = fill ? b : b + Vector2.one;
            int i = mesh.currentVertCount;
            mesh.AddVert(min, tint, Vector2.zero);
            mesh.AddVert(new Vector2(min.x,max.y), tint, Vector2.zero);
            mesh.AddVert(max, tint, Vector2.zero);
            mesh.AddVert(new Vector2(max.x,min.y), tint, Vector2.zero);
            mesh.AddTriangle(i,i+1,i+2);
            mesh.AddTriangle(i,i+2,i+3);
        }
    }
}
