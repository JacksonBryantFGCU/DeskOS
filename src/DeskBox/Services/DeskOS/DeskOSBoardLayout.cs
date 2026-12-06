using System.Globalization;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// Board layouts for the DeskOS widget board, in the spirit of Windows snap layouts:
/// a layout splits the board into columns, and each column into equal rows.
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
    public static RectInt32[] Compute(RectInt32 area, string spec, int gap)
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
            int y = area.Y;
            for (int row = 0; row < column.Count; row++)
            {
                int bottom = row == column.Count - 1
                    ? area.Y + area.Height
                    : area.Y + (int)Math.Round(usableHeight * (row + 1) / (double)column.Count) + gap * row;
                slots.Add(new RectInt32(x, y, width, Math.Max(1, bottom - y)));
                y = bottom + gap;
            }

            x = columnRight + gap;
        }

        return [.. slots];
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
