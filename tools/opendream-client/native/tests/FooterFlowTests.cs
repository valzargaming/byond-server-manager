using Civ13.Launcher;

// The launcher footer's wrapping (FooterFlow): one row when it fits, more rows and no cut-off control when it does not.
internal static class FooterFlowTests {
    public static int Run() {
        var assertions = 0;
        void Require(bool ok, string why) { assertions++; if (!ok) throw new Exception(why); }
        // Two links then three tools; the last tool has no right margin, like "Server management".
        FooterItem[] items = [new(80, 20, 6), new(60, 20, 14), new(120, 22, 14), new(200, 20, 14), new(100, 20, 0)];

        var wide = FooterFlow.Arrange(items, 2, 1000, 2, out var height);
        Require(height == 22 && wide.All(spot => spot.Y == 0), "A wide footer is one row.");
        Require(wide[0].X == 0 && wide[1].X == 86, "The links start at the left edge.");
        Require(wide[2].X == 552 && wide[4].X + items[4].Width == 1000, "The tools end at the right edge.");
        // 146 of links, a 14 gap and 448 of tools: 608 is the narrowest single row.
        Require(FooterFlow.Arrange(items, 2, 608, 2, out height).All(spot => spot.Y == 0) && height == 22, "The row was wrapped too early.");

        var two = FooterFlow.Arrange(items, 2, 607, 2, out height);
        Require(height == 44 && two[1].Y == 0 && two[2].Y == 22 && two[4].Y == 22 && two[4].X + items[4].Width == 607,
            "The tools did not move under the links.");

        foreach (var width in new[] { 0, 50, 150, 250, 330, 460, 607, 608, 2000 }) {
            var spots = FooterFlow.Arrange(items, 2, width, 2, out height);
            for (var i = 0; i < items.Length; i++) {
                Require(spots[i].X >= 0 && (spots[i].X + items[i].Width <= width || spots[i].X == 0), $"Item {i} is cut off at width {width}.");
                Require(spots[i].Y + items[i].Height <= height, $"Item {i} is under the footer at width {width}.");
                for (var j = 0; j < i; j++)
                    Require(spots[i].Y != spots[j].Y || spots[i].X >= spots[j].X + items[j].Width, $"Items {j} and {i} overlap at width {width}.");
            }
        }
        var narrow = FooterFlow.Arrange(items, 2, 250, 2, out height);
        Require(narrow[2].Y == 22 && narrow[3].Y == 46 && narrow[4].Y == 68 && height == 88 && narrow[3].X == 50, "A narrow footer wraps each group.");

        // A tool that shows later or grows its text only adds rows.
        Require(FooterFlow.Arrange([.. items[..2], .. items[4..]], 2, 300, 2, out height).Length == 3 && height == 20, "Hidden tools still took room.");
        Require(FooterFlow.Arrange([], 0, 300, 2, out height).Length == 0 && height == 0, "An empty footer has a height.");
        return assertions;
    }
}
