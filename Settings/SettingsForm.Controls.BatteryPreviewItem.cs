using HyperXBatteryTray;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Xml.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using HyperXBatteryTray.Devices;

namespace HyperXBatteryTray.Settings;

public sealed partial class SettingsForm : Form
{
    private sealed class BatteryPreviewItem : Control
    {
        private const int PreviewIconLogicalSize = 24;
        private const int PreviewLabelHorizontalInsetLogical = 4;
        private const int PreviewMinimumLineHeightLogical = 14;
        private const int PreviewMinimumIconLogicalSize = 20;
        private const int PreviewIconLabelGapLogical = 2;

        private readonly BatteryPreviewKind _kind;
        private readonly Color _accentColor;
        private readonly string _label;
        private readonly bool _showTile;
        private readonly string? _levelIconStem;
        private Bitmap? _icon;
        private int _iconSize;
        private bool _dark;

        public BatteryPreviewItem(
            BatteryPreviewKind kind,
            Color accentColor,
            string label,
            string? levelIconStem = null,
            bool showTile = false)
        {
            _kind = kind;
            _accentColor = accentColor;
            _label = label;
            _levelIconStem = levelIconStem;
            _showTile = showTile;

            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.SupportsTransparentBackColor |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool DarkMode
        {
            get => _dark;
            set
            {
                if (_dark == value)
                    return;
                _dark = value;
                _iconSize = 0;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.CompositingQuality = CompositingQuality.HighQuality;
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (_showTile)
            {
                int tileInset = ScaleLogical(1);
                RectangleF tile = new(tileInset, tileInset, Math.Max(1, Width - ScaleLogical(2)), Math.Max(1, Height - ScaleLogical(2)));
                Color tileBackground = _dark ? Color.FromArgb(23, 27, 30) : Color.FromArgb(245, 247, 250);
                Color tileBorder = _dark ? Color.FromArgb(57, 63, 69) : Color.FromArgb(211, 216, 224);
                using Brush tileBrush = new SolidBrush(tileBackground);
                using Pen tilePen = new(tileBorder, 1f);
                e.Graphics.FillRoundedRectangle(tileBrush, tile, ScaleLogical(8));
                e.Graphics.DrawRoundedRectangle(tilePen, tile, ScaleLogical(8));
            }

            using Font labelFont = new("Segoe UI", 8.2f);
            int labelHorizontalInset = ScaleLogical(PreviewLabelHorizontalInsetLogical);
            int availableLabelWidth = Math.Max(1, Width - labelHorizontalInset * 2);
            Size singleLineSize = TextRenderer.MeasureText(
                _label,
                labelFont,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int lineHeight = Math.Max(ScaleLogical(PreviewMinimumLineHeightLogical), TextRenderer.MeasureText(
                "Ag",
                labelFont,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height);
            bool needsSecondLine = singleLineSize.Width > availableLabelWidth;
            int desiredLabelHeight = lineHeight * (needsSecondLine ? 2 : 1);
            int minimumIconAreaHeight = ScaleLogical(PreviewMinimumIconLogicalSize) + ScaleLogical(PreviewIconLabelGapLogical);
            int labelHeight = Math.Min(
                desiredLabelHeight,
                Math.Max(lineHeight, Height - minimumIconAreaHeight));
            int iconAreaHeight = Math.Max(
                ScaleLogical(PreviewMinimumIconLogicalSize),
                Height - labelHeight - ScaleLogical(PreviewIconLabelGapLogical));
            int availableIconSize = Math.Max(
                1,
                Math.Min(
                    Width - ScaleLogical(12),
                    iconAreaHeight - ScaleLogical(PreviewIconLabelGapLogical)));
            int iconSize = Math.Min(ScaleLogical(PreviewIconLogicalSize), availableIconSize);

            float contentHeight = iconSize + labelHeight;
            float contentTop = _showTile
                ? Math.Max(0f, (Height - contentHeight) / 2f)
                : 1f;

            RectangleF iconRect = new(
                (Width - iconSize) / 2f,
                contentTop,
                iconSize,
                iconSize);

            if (_iconSize != iconSize)
            {
                _icon?.Dispose();
                _iconSize = iconSize;
                _icon = LoadPreviewIcon(_dark, iconSize, _kind switch
                {
                    BatteryPreviewKind.Charging => "_charging",
                    BatteryPreviewKind.Level => "_" + _levelIconStem,
                    _ => ""
                });
            }
            if (_icon != null)
            {
                if (_kind == BatteryPreviewKind.Solid)
                    DrawTinted(e.Graphics, _icon, iconRect, _accentColor);
                else
                    e.Graphics.DrawImage(_icon, iconRect);
            }

            Color text = _dark ? Color.WhiteSmoke : LightText;
            Rectangle labelRect = _showTile
                ? new Rectangle(labelHorizontalInset, (int)Math.Round(contentTop + iconSize), availableLabelWidth, labelHeight)
                : new Rectangle(labelHorizontalInset, Height - labelHeight, availableLabelWidth, labelHeight);
            TextRenderer.DrawText(
                e.Graphics,
                _label,
                labelFont,
                labelRect,
                text,
                TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.WordBreak |
                TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis);
        }

        private int ScaleLogical(int logicalValue) =>
            PngIconCache.ScaleLogicalToInt(logicalValue, DeviceDpi);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _icon?.Dispose();
            base.Dispose(disposing);
        }
    }

    private static Bitmap? LoadPreviewIcon(bool dark, int size, string suffix)
    {
        try
        {
            string path = AssetPaths.GetThemeIconPath(dark, (dark ? "dark" : "light") + suffix + ".ico");
            if (!File.Exists(path)) return null;
            int pixels = HyperXBatteryMonitorApplicationContext.GetSourceIconSize(Math.Max(32, size));
            using Icon icon = new(path, pixels, pixels);
            return icon.ToBitmap();
        }
        catch { return null; }
    }

    private static void DrawTinted(Graphics graphics, Bitmap source, RectangleF bounds, Color color)
    {
        // Replace RGB while retaining the source alpha and fractional DPI placement.
        using ImageAttributes attributes = new();
        attributes.SetColorMatrix(new ColorMatrix
        {
            Matrix00 = 0, Matrix11 = 0, Matrix22 = 0,
            Matrix40 = color.R / 255f, Matrix41 = color.G / 255f, Matrix42 = color.B / 255f
        });
        PointF[] corners = [bounds.Location, new(bounds.Right, bounds.Top), new(bounds.Left, bounds.Bottom)];
        graphics.DrawImage(source, corners, new RectangleF(0, 0, source.Width, source.Height),
            GraphicsUnit.Pixel, attributes);
    }
}
