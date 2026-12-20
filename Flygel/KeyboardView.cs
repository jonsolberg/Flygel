using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Flygel;

/// <summary>An 88-key keyboard that shows which keys are held.</summary>
public sealed class KeyboardView : Control
{
    private const int First = 21, Last = 108; // A0..C8
    private readonly bool[] shown = new bool[128];
    private bool sustainShown;

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color Accent { get; set; } = Color.FromArgb(0, 120, 215);

    public KeyboardView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    /// <summary>Updates the view; repaints only if something changed.</summary>
    public void UpdateKeys(int[] held, bool sustain)
    {
        bool changed = sustain != sustainShown;
        for (int k = 0; k < 128; k++)
        {
            bool h = held[k] > 0;
            if (h != shown[k]) { shown[k] = h; changed = true; }
        }
        sustainShown = sustain;
        if (changed) Invalidate();
    }

    private static bool IsBlack(int key) => (key % 12) is 1 or 3 or 6 or 8 or 10;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;
        g.Clear(BackColor);

        int whiteCount = 0;
        for (int k = First; k <= Last; k++) if (!IsBlack(k)) whiteCount++;

        float w = (Width - 1) / (float)whiteCount;
        float h = Height - 1;
        float blackW = w * 0.62f, blackH = h * 0.62f;

        using var whiteBrush = new SolidBrush(Color.White);
        using var blackBrush = new SolidBrush(Color.FromArgb(30, 30, 30));
        using var accentBrush = new SolidBrush(Accent);
        using var darkAccent = new SolidBrush(Color.FromArgb(Accent.R * 4 / 5, Accent.G * 4 / 5, Accent.B * 4 / 5));
        using var border = new Pen(Color.FromArgb(120, 120, 120));

        int i = 0;
        for (int k = First; k <= Last; k++)
        {
            if (IsBlack(k)) continue;
            var r = new RectangleF(i * w, 0, w, h);
            g.FillRectangle(shown[k] ? accentBrush : whiteBrush, r);
            g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
            if (k == 60) // middle C marker
            {
                using var dot = new SolidBrush(Color.FromArgb(150, 150, 150));
                float d = Math.Max(3f, w * 0.3f);
                g.FillEllipse(dot, r.X + (w - d) / 2, h - d - 3, d, d);
            }
            i++;
        }

        i = 0;
        for (int k = First; k <= Last; k++)
        {
            if (IsBlack(k)) continue;
            if (k + 1 <= Last && IsBlack(k + 1))
            {
                var r = new RectangleF((i + 1) * w - blackW / 2, 0, blackW, blackH);
                g.FillRectangle(shown[k + 1] ? darkAccent : blackBrush, r);
            }
            i++;
        }

        if (sustainShown)
        {
            using var bar = new SolidBrush(Accent);
            g.FillRectangle(bar, 0, 0, Width, 3);
        }
    }
}
