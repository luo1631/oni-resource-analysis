using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

// Small, demand-driven material networks. All variables are nonnegative. Each
// inequality has a nonnegative RHS, so the slack basis is feasible at zero.
// Objectives are ordered, never added across units (kg, kcal, items).
internal sealed class SupplyProgram(int variables)
{
    private const double Eps = 1e-9;
    private readonly List<(double[] Row, double Limit)> constraints = new();
    private readonly List<double[]> goals = new();
    internal double[] Prices { get; private set; }

    internal int Bound(double[] row, double limit)
    {
        constraints.Add((row, limit));
        return constraints.Count - 1;
    }

    internal void Maximize(double[] objective) => goals.Add(objective);

    internal double[] Solve()
    {
        int m = constraints.Count, width = variables + m, height = m + goals.Count;
        if (m == 0 || goals.Count == 0 || width > 700) return null;
        var table = new double[height][];
        var basis = new int[m];
        for (int i = 0; i < height; i++)
        {
            var row = table[i] = new double[width + 1];
            var coefficients = i < m ? constraints[i].Row : goals[i - m];
            if (coefficients.Length != variables || coefficients.Any(v => !double.IsFinite(v))) return null;
            Array.Copy(coefficients, row, variables);
            if (i >= m) continue;
            if (constraints[i].Limit < 0 || !double.IsFinite(constraints[i].Limit)) return null;
            row[basis[i] = variables + i] = 1;
            row[width] = constraints[i].Limit;
        }

        // Bland's order handles degenerate pivots in closed loops. A failed or
        // oversized solve is reported as unknown, never as a zero supply.
        long operations = 0;
        for (int pass = 0; pass < 2048; pass++)
        {
            int enter = -1;
            for (int j = 0; j < width && enter < 0; j++)
                for (int k = m; k < height; k++)
                    if (Math.Abs(table[k][j]) > Eps)
                    {
                        if (table[k][j] > Eps) enter = j;
                        break;
                    }
            if (enter < 0)
            {
                var result = new double[variables];
                for (int i = 0; i < m; i++)
                    if (basis[i] < variables) result[basis[i]] = Math.Max(0, table[i][width]);
                if (result.Any(x => !double.IsFinite(x))) return null;
                foreach (var (row, limit) in constraints)
                {
                    double used = 0;
                    for (int j = 0; j < variables; j++) used += row[j] * result[j];
                    if (!double.IsFinite(used) || used - limit > 1e-6 * Math.Max(1, limit)) return null;
                }
                Prices = Enumerable.Range(0, m).Select(i => -table[m][variables + i]).ToArray();
                return result;
            }

            int leave = -1;
            double best = double.PositiveInfinity;
            for (int i = 0; i < m; i++)
            {
                if (table[i][enter] <= Eps) continue;
                double ratio = Math.Max(0, table[i][width]) / table[i][enter];
                if (ratio < best - Eps || Math.Abs(ratio - best) <= Eps && (leave < 0 || basis[i] < basis[leave]))
                {
                    leave = i;
                    best = ratio;
                }
            }
            if (leave < 0) return null;
            basis[leave] = enter;
            var pivot = table[leave];
            double divisor = pivot[enter];
            for (int j = 0; j <= width; j++) pivot[j] /= divisor;
            for (int i = 0; i < height; i++)
            {
                if (i == leave) continue;
                var row = table[i];
                double factor = row[enter];
                if (factor == 0) continue;
                if ((operations += width + 1) > 24000000) return null;
                for (int j = 0; j <= width; j++) row[j] -= factor * pivot[j];
                row[enter] = 0;
            }
        }
        return null;
    }
}
