using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

internal sealed class SupplyNetwork
{
    private const double Tolerance = 1e-8;
    internal const int Source = 0;
    internal const int Sink = 1;

    internal sealed class Link(int from, int to, double capacity)
    {
        internal readonly int From = from;
        internal readonly int To = to;
        internal double Remaining = capacity;
        internal Link Back;
        internal double Delivered => Back.Remaining;
    }

    private readonly List<List<Link>> outgoing = new() { new(), new() };
    private readonly List<Link> links = new();

    internal int AddNode()
    {
        outgoing.Add(new());
        return outgoing.Count - 1;
    }

    internal Link Connect(int from, int to, double capacity)
    {
        var forward = new Link(from, to, capacity);
        var reverse = new Link(to, from, 0);
        forward.Back = reverse;
        reverse.Back = forward;
        outgoing[from].Add(forward);
        outgoing[to].Add(reverse);
        links.Add(forward);
        links.Add(reverse);
        return forward;
    }

    internal void Reserve(IEnumerable<(Link Link, double Amount)> demands)
    {
        var reservation = demands.ToArray();
        if (reservation.Length == 0) return;
        foreach (var (link, amount) in reservation)
            link.Remaining = amount;
        Maximize();
        foreach (var (link, _) in reservation)
            link.Remaining = 0;
    }

    internal void Share(IEnumerable<(Link Link, double Amount)> demands)
    {
        var active = demands.ToArray();
        if (active.Length == 0) return;
        var checkpoint = new double[links.Count];
        while (active.Length > 0)
        {
            for (int i = 0; i < links.Count; i++) checkpoint[i] = links[i].Remaining;
            if (TryShare(1))
                break;

            double low = 0, high = 1;
            for (int pass = 0; pass < 30; pass++)
            {
                double fraction = (high + low) / 2;
                if (TryShare(fraction))
                    low = fraction;
                else
                    high = fraction;
            }

            // The residual cut locates consumers that cannot grow their share without taking it from another.
            TryShare(high);
            foreach (var (link, _) in active)
                link.Remaining = 0;
            Search(stopAtSink: false);
            var remaining = active.Where(item =>
                Reached(item.Link.From) && item.Amount - item.Link.Delivered > Tolerance).ToArray();
            if (remaining.Length == active.Length)
                break;
            active = remaining;

            bool TryShare(double fraction)
            {
                for (int index = 0; index < links.Count; index++)
                    links[index].Remaining = checkpoint[index];
                foreach (var (link, amount) in active)
                    link.Remaining = Math.Max(0, (amount - link.Delivered) * fraction);
                Maximize();
                foreach (var (link, _) in active)
                    if (!(link.Remaining <= Tolerance)) return false;
                return true;
            }
        }
    }

    private void Maximize()
    {
        while (Search(stopAtSink: true))
        {
            double amount = double.PositiveInfinity;
            for (var step = path[Sink]; step != null; step = path[step.From])
                amount = Math.Min(amount, step.Remaining);
            for (var step = path[Sink]; step != null; step = path[step.From])
            {
                step.Remaining -= amount;
                step.Back.Remaining += amount;
            }
        }
    }

    // One predecessor per reached node doubles as the visited set across flow and cut searches.
    private Link[] path = Array.Empty<Link>();
    private readonly Queue<int> pending = new();
    private bool Reached(int node) => node == Source || path[node] != null;

    private bool Search(bool stopAtSink)
    {
        if (path.Length < outgoing.Count) path = new Link[outgoing.Count];
        else Array.Clear(path, 0, path.Length);
        pending.Clear();
        pending.Enqueue(Source);
        while (pending.TryDequeue(out int node))
            foreach (var edge in outgoing[node])
            {
                if (edge.Remaining <= Tolerance || Reached(edge.To) || !stopAtSink && edge.To == Sink)
                    continue;
                path[edge.To] = edge;
                if (edge.To == Sink)
                    return true;
                pending.Enqueue(edge.To);
            }
        return false;
    }
}
