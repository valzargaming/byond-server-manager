namespace Civ13.Launcher;

// One control of the launcher window's footer. Width and Height include its left, top and bottom margins;
// Gap is its right margin, which counts only between two controls on the same row.
public readonly record struct FooterItem(int Width, int Height, int Gap);

// Where the footer's controls go (Gui/FooterPanel.cs). The first leftCount items are the community links,
// the rest the tools. While everything fits on one row the links sit on the left and the tools end at the
// right edge. Otherwise the links take the first rows and the tools the rows under them, each group
// wrapping at the given width, so a narrow window gets a taller footer and nothing is cut off.
public static class FooterFlow {
    public static (int X, int Y)[] Arrange(IReadOnlyList<FooterItem> items, int leftCount, int width, int rowGap, out int height) {
        var spots = new (int X, int Y)[items.Count];
        leftCount = Math.Clamp(leftCount, 0, items.Count);
        int Span(int from, int to) {
            var span = 0;
            for (var i = from; i < to; i++) span += items[i].Width + (i + 1 < to ? items[i].Gap : 0);
            return span;
        }
        var y = 0;
        void Row(int from, int to, int x) {
            var tall = 0;
            for (var i = from; i < to; i++) {
                spots[i] = (x, y);
                x += items[i].Width + items[i].Gap;
                tall = Math.Max(tall, items[i].Height);
            }
            y += tall + rowGap;
        }
        void Rows(int from, int to, bool alignRight) {
            while (from < to) {
                // A row always takes one item, so an item wider than the footer still gets a row of its own.
                var end = from + 1;
                while (end < to && Span(from, end + 1) <= width) end++;
                Row(from, end, alignRight ? Math.Max(0, width - Span(from, end)) : 0);
                from = end;
            }
        }
        var between = leftCount > 0 && leftCount < items.Count ? items[leftCount - 1].Gap : 0;
        var toolSpan = Span(leftCount, items.Count);
        if (Span(0, leftCount) + between + toolSpan <= width) {
            var tall = 0;
            foreach (var item in items) tall = Math.Max(tall, item.Height);
            Row(0, leftCount, 0);
            y = 0;
            Row(leftCount, items.Count, width - toolSpan);
            height = tall;
            return spots;
        }
        Rows(0, leftCount, false);
        Rows(leftCount, items.Count, true);
        height = Math.Max(0, y - rowGap);
        return spots;
    }
}
