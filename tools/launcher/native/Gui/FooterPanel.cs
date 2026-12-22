using System.Drawing;
using System.Windows.Forms;

namespace Civ13.Launcher.Gui;

// The launcher window's bottom strip: community links on the left, tools on the right. Some tools show
// only sometimes and their text grows ("Friends (3 online) - 2 new"), so the strip places its controls
// itself (FooterFlow): one row while they fit, more rows in a narrow window. Docked with AutoSize, the
// window asks GetPreferredSize for the height at its width, so the strip grows and shrinks with the rows.
internal sealed class FooterPanel : Panel {
    private readonly List<Control> links = [], tools = [];
    // Each control's own Visible setting. Control.Visible is false for all of them until the window shows.
    private readonly Dictionary<Control, bool> shown = [];

    public void AddLink(Control control) => Add(links, control);
    public void AddTool(Control control) => Add(tools, control);

    private void Add(List<Control> group, Control control) {
        group.Add(control);
        shown[control] = control.Visible;
        control.VisibleChanged += (_, _) => { if (control.Visible) shown[control] = true; else if (Visible) shown[control] = false; };
        Controls.Add(control);
    }

    public override Size GetPreferredSize(Size proposedSize) {
        var width = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : Width;
        return new Size(width, Arrange(width, false));
    }

    protected override void OnLayout(LayoutEventArgs levent) {
        base.OnLayout(levent);
        var height = Arrange(ClientSize.Width, true);
        // A control appeared, went away or changed its text: have the window give the strip its new height.
        if (AutoSize && height != Height && Parent is { } parent) parent.PerformLayout(this, "PreferredSize");
    }

    protected override void OnVisibleChanged(EventArgs e) {
        base.OnVisibleChanged(e);
        if (Visible) PerformLayout();
    }

    private int Arrange(int width, bool place) {
        var entries = new List<(Control Control, Size Size)>();
        void Measure(List<Control> group) {
            foreach (var control in group)
                if (Visible ? shown[control] = control.Visible : shown[control])
                    entries.Add((control, control.AutoSize ? control.GetPreferredSize(Size.Empty) : control.Size));
        }
        Measure(links);
        var linkCount = entries.Count;
        Measure(tools);
        var items = entries.Select(entry => new FooterItem(entry.Control.Margin.Left + entry.Size.Width,
            entry.Control.Margin.Vertical + entry.Size.Height, entry.Control.Margin.Right)).ToList();
        var spots = FooterFlow.Arrange(items, linkCount, Math.Max(0, width - Padding.Horizontal), LogicalToDeviceUnits(2), out var height);
        if (place)
            for (var i = 0; i < entries.Count; i++) {
                var (control, size) = entries[i];
                control.SetBounds(Padding.Left + spots[i].X + control.Margin.Left, Padding.Top + spots[i].Y + control.Margin.Top, size.Width, size.Height);
            }
        return height + Padding.Vertical;
    }
}
