using System.Globalization;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// Board layouts for the DeskOS widget board, in the spirit of Windows snap layouts:
/// a layout splits the board into columns, and each column into rows (equal unless you've
/// dragged a split: see <see cref="MoveSplit"/>).
/// A layout is written as column counts separated by '|', for example "1|2" (one
/// full-height widget on the left, two stacked on the right) or "2|2" (a 2x2 grid).
/// A column can carry a width weight: "1@2|2" makes the left column twice as wide.
/// "natural" keeps every widget at its own size and stacks them in columns.
/// Pure geometry, no windows, so it can be unit tested.
/// </summary>
internal static class DeskOSBoardLayout
{
    public const string Natural = "natural";
    public const int MaxFillWidgets = 12;

    public readonly record struct Column(int Count, double Weight);

    public static bool TryParse(string? spec, out Column[] columns)
    {
        columns = [];
        if (string.IsNullOrWhiteSpace(spec) || spec.Trim() == Natural)
        {
            return false;
        }

        var parsed = new List<Column>();
        foreach (string part in spec.Split('|', StringSplitOptions.TrimEntries))
        {
            string countText = part;
            double weight = 1;
            int at = part.IndexOf('@');
            if (at >= 0)
            {
                countText = part[..at];
                if (!double.TryParse(part[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out weight) ||
                    !double.IsFinite(weight) || weight <= 0 || weight > 10)
                {
                    return false;
                }
            }

            if (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                count < 1 || count > MaxFillWidgets)
            {
                return false;
            }

            parsed.Add(new Column(count, weight));
        }

        if (parsed.Count is < 1 or > 4)
        {
            return false;
        }

        columns = [.. parsed];
        return true;
    }

    public static int CountOf(string? spec) =>
        TryParse(spec, out Column[] columns) ? columns.Sum(column => column.Count) : 0;

    /// <summary>The layouts offered for <paramref name="count"/> widgets, best default first.</summary>
    public static IReadOnlyList<string> Candidates(int count)
    {
        switch (count)
        {
            case <= 0:
                return [];
            case 1:
                return ["1"];
            case 2:
                return ["1|1", "2"];
            case 3:
                return ["1|2", "2|1", "1|1|1", "3"];
            case 4:
                return ["2|2", "1|3", "3|1", "4"];
            case 5:
                return ["2|3", "3|2", "1|4", "1|2|2"];
            case 6:
                return ["3|3", "2|2|2", "2|4", "4|2"];
        }

        if (count > MaxFillWidgets)
        {
            return [];
        }

        int half = count / 2;
        int third = count / 3;
        int rest = count - 2 * third;
        string threeColumns = rest - third > 1
            ? $"{third}|{third + 1}|{count - 2 * third - 1}"
            : $"{third}|{third}|{rest}";
        return
        [
            $"{half}|{count - half}",
            threeColumns,
            $"1|{count - 1}",
            $"{count - half}|{half}",
        ];
    }

    public static string DefaultSpec(int count) =>
        Candidates(count) is { Count: > 0 } candidates ? candidates[0] : Natural;

    /// <summary>
    /// Slots for every widget in order: down the first column, then the next.
    /// The slots exactly fill <paramref name="area"/>, separated by <paramref name="gap"/>.
    /// </summary>
    public static RectInt32[] Compute(RectInt32 area, string spec, int gap, IReadOnlyList<double[]>? rowWeights = null)
    {
        if (!TryParse(spec, out Column[] columns))
        {
            return [];
        }

        gap = Math.Max(0, gap);
        int usableWidth = area.Width - gap * (columns.Length - 1);
        double totalWeight = columns.Sum(column => column.Weight);
        var slots = new List<RectInt32>();
        int x = area.X;
        double consumed = 0;
        for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
        {
            Column column = columns[columnIndex];
            consumed += column.Weight;
            int columnRight = columnIndex == columns.Length - 1
                ? area.X + area.Width
                : area.X + (int)Math.Round(usableWidth * consumed / totalWeight) + gap * columnIndex;
            int width = Math.Max(1, columnRight - x);
            int usableHeight = area.Height - gap * (column.Count - 1);
            double[] splits = Boundaries(WeightsFor(rowWeights, columnIndex, column.Count));
            int y = area.Y;
            for (int row = 0; row < column.Count; row++)
            {
                int bottom = row == column.Count - 1
                    ? area.Y + area.Height
                    : area.Y + (int)Math.Round(usableHeight * splits[row]) + gap * row;
                slots.Add(new RectInt32(x, y, width, Math.Max(1, bottom - y)));
                y = bottom + gap;
            }

            x = columnRight + gap;
        }

        return [.. slots];
    }

    /// <summary>Equal fractions that add up to 1.</summary>
    public static double[] Equal(int count) => Enumerable.Repeat(1.0 / Math.Max(1, count), Math.Max(1, count)).ToArray();

    /// <summary>Row fractions for one column: the saved ones when they match, else equal.</summary>
    public static double[] WeightsFor(IReadOnlyList<double[]>? rowWeights, int column, int count)
    {
        if (rowWeights is not null && column < rowWeights.Count && rowWeights[column] is { } weights &&
            weights.Length == count && weights.All(w => double.IsFinite(w) && w > 0))
        {
            double sum = weights.Sum();
            return weights.Select(w => w / sum).ToArray();
        }

        return Equal(count);
    }

    /// <summary>Where each split sits, as a fraction from the top (or left): one fewer than the weights.</summary>
    public static double[] Boundaries(double[] weights)
    {
        var splits = new double[Math.Max(0, weights.Length - 1)];
        double sum = 0;
        for (int index = 0; index < splits.Length; index++)
        {
            sum += weights[index];
            splits[index] = sum;
        }

        return splits;
    }

    /// <summary>Which column and row the widget at <paramref name="index"/> sits in (down each column, then the next).</summary>
    public static (int Column, int Row) Locate(IReadOnlyList<Column> columns, int index)
    {
        for (int column = 0; column < columns.Count; column++)
        {
            if (index < columns[column].Count)
            {
                return (column, index);
            }

            index -= columns[column].Count;
        }

        return (-1, -1);
    }

    /// <summary>
    /// Moves one split to where the user let go of an edge. <paramref name="split"/> is the
    /// split after item <paramref name="split"/>; <paramref name="edgePx"/> is where that item now
    /// ends, measured from the start of the usable length (<paramref name="usablePx"/>, gaps
    /// excluded). Within <paramref name="snapPx"/> of a natural split (quarters, thirds, half,
    /// or the equal split) it snaps there; otherwise it stays exactly where it was dropped. The
    /// two items either side keep at least their minimum sizes; nothing else moves.
    /// </summary>
    public static double[] MoveSplit(double[] weights, int split, double edgePx, double usablePx, double minBeforePx, double minAfterPx, double snapPx)
    {
        if (weights.Length < 2 || split < 0 || split >= weights.Length - 1 || usablePx <= 0)
        {
            return weights;
        }

        double sum = weights.Sum();
        double[] w = weights.Select(x => x / sum).ToArray();
        double[] splits = Boundaries(w);
        double before = split == 0 ? 0 : splits[split - 1];
        double after = split + 1 < splits.Length ? splits[split + 1] : 1;
        double fraction = edgePx / usablePx;

        double best = double.MaxValue;
        double snapped = fraction;
        foreach (double candidate in SnapPoints(w.Length, split))
        {
            double distance = Math.Abs(candidate - fraction) * usablePx;
            if (distance <= snapPx && distance < best && candidate > before && candidate < after)
            {
                best = distance;
                snapped = candidate;
            }
        }

        double low = before + minBeforePx / usablePx;
        double high = after - minAfterPx / usablePx;
        if (low > high)
        {
            return w; // no room to move this split at all
        }

        double final = Math.Clamp(snapped, low, high);
        w[split] = final - before;
        w[split + 1] = after - final;
        return w;
    }

    /// <summary>Natural places for a split: quarters, thirds, half, and where the equal layout puts it.</summary>
    private static IEnumerable<double> SnapPoints(int count, int split)
    {
        yield return (split + 1) / (double)count;
        foreach (int parts in new[] { 2, 3, 4 })
        {
            for (int k = 1; k < parts; k++)
            {
                yield return k / (double)parts;
            }
        }
    }

    /// <summary>The spec with new column widths, for example "2@1.38|2@0.62".</summary>
    public static string WithColumnWeights(IReadOnlyList<Column> columns, double[] weights)
    {
        double scale = columns.Count / weights.Sum();
        return string.Join("|", columns.Select((column, index) =>
        {
            double weight = weights[index] * scale;
            return Math.Abs(weight - 1) < 0.005
                ? column.Count.ToString(CultureInfo.InvariantCulture)
                : column.Count.ToString(CultureInfo.InvariantCulture) + "@" + weight.ToString("0.##", CultureInfo.InvariantCulture);
        }));
    }

    /// <summary>True when every widget's minimum size fits its slot.</summary>
    public static bool Fits(IReadOnlyList<RectInt32> slots, IReadOnlyList<SizeInt32> minimums)
    {
        if (slots.Count != minimums.Count)
        {
            return false;
        }

        for (int index = 0; index < slots.Count; index++)
        {
            if (minimums[index].Width > slots[index].Width || minimums[index].Height > slots[index].Height)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The layout to use: the preferred one when it suits this many widgets and fits,
    /// otherwise the first candidate that fits, otherwise <see cref="Natural"/>.
    /// </summary>
    public static string Resolve(string? preferred, RectInt32 area, int gap, IReadOnlyList<SizeInt32> minimums)
    {
        int count = minimums.Count;
        if (preferred?.Trim() == Natural || count == 0 || count > MaxFillWidgets)
        {
            return Natural;
        }

        if (CountOf(preferred) == count && Fits(Compute(area, preferred!, gap), minimums))
        {
            return preferred!.Trim();
        }

        foreach (string candidate in Candidates(count))
        {
            if (Fits(Compute(area, candidate, gap), minimums))
            {
                return candidate;
            }
        }

        return Natural;
    }
}
