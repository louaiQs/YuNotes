using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using YuNotes.Models;
using YuNotes.Tools;
using Colors = Microsoft.UI.Colors;

namespace YuNotes.Controls;

/// <summary>How tape appears in a picture made for the AI.</summary>
public enum AiTape
{
    Covered,      // every strip covers its answer
    AsOnScreen,   // strips the user has revealed stay see-through
    Seen,         // no tape: the AI may read the answers
}

public sealed partial class PageCanvas
{
    // Longest side of a picture sent to an AI. The services shrink larger ones
    // themselves, so more pixels would only cost time.
    private const float AiPictureSide = 1600f;

    /// <summary>The whole page for the AI. A tall page (one with space added, for
    /// example) goes in several parts: in one picture its writing would be tiny.</summary>
    public List<byte[]> RenderPageForAi(AiTape tape, IReadOnlyList<(int Line, Bbox Box)> lines, bool numbers)
    {
        var result = new List<byte[]>();
        foreach (var (top, bottom) in AiPageParts((float)Page.Width, (float)Page.Height, lines))
            result.Add(RenderForAi(new Bbox(0, top, (float)Page.Width, bottom - top), tape,
                                   numbers ? lines.Where(l => l.Box.Bottom > top && l.Box.Y < bottom).ToList() : null));
        return result;
    }

    /// <summary>Where a page is cut into parts at most one and a half times as tall
    /// as wide, between two lines of writing where that is possible.</summary>
    internal static List<(float Top, float Bottom)> AiPageParts(float width, float height, IReadOnlyList<(int Line, Bbox Box)> lines)
    {
        float part = MathF.Max(width * 1.5f, height / 6);
        var result = new List<(float, float)>();
        float top = 0;
        while (height - top > part * 1.1f)
        {
            float cut = top + part, at = cut;
            for (int i = 0; i < 12; i++)   // up out of any line the cut goes through
            {
                var through = lines.Where(l => l.Box.Y < at && l.Box.Bottom > at).ToList();
                if (through.Count == 0) break;
                at = through.Min(l => l.Box.Y) - 2;
            }
            if (at < top + part * 0.5f) at = cut;
            result.Add((top, at));
            top = at;
        }
        result.Add((top, height));
        return result;
    }

    internal static void DrawLineNumbers(CanvasDrawingSession ds, IReadOnlyList<(int Line, Bbox Box)> lines, Bbox shown, float scale)
    {
        var red = Windows.UI.Color.FromArgb(255, 220, 0, 40);
        float px = 1 / scale;   // one pixel of the picture
        using var format = new Microsoft.Graphics.Canvas.Text.CanvasTextFormat
        {
            FontFamily = "Segoe UI", FontSize = 17 * px, FontWeight = new Windows.UI.Text.FontWeight(700),
            WordWrapping = Microsoft.Graphics.Canvas.Text.CanvasWordWrapping.NoWrap,
        };
        foreach (var (line, box) in lines)
        {
            float top = MathF.Max(box.Y, shown.Y), bottom = MathF.Min(box.Bottom, shown.Bottom);
            using var text = new Microsoft.Graphics.Canvas.Text.CanvasTextLayout(ds, $"{line + 1}", format, 0, 0);
            float w = (float)text.LayoutBounds.Width, h = (float)text.LayoutBounds.Height;
            float x = MathF.Max(shown.X + px, box.X - w - 9 * px);
            float y = Math.Clamp((top + bottom - h) / 2, shown.Y, MathF.Max(shown.Y, shown.Bottom - h));
            ds.FillRectangle(x - px, y + 3 * px, w + 2 * px, h - 6 * px, Windows.UI.Color.FromArgb(215, 255, 255, 255));
            ds.DrawTextLayout(text, x, y, red);
            // How far down the line goes, for one with a matrix or a fraction.
            float bar = MathF.Max(x + w + 3 * px, box.X - 4 * px);
            ds.DrawLine(bar, top, bar, bottom, red, 1.5f * px);
        }
    }

    /// <summary>A picture of part of the page for the AI, on white, sized so
    /// handwriting stays readable. Works for pages that aren't on screen. With
    /// `lines`, the number of each line stands in red left of it, so the AI can
    /// say which one it means.</summary>
    public byte[] RenderForAi(Bbox region, AiTape tape, IReadOnlyList<(int Line, Bbox Box)>? lines = null)
    {
        float x0 = MathF.Max(0, region.X), y0 = MathF.Max(0, region.Y);
        float x1 = MathF.Min((float)Page.Width, region.Right), y1 = MathF.Min((float)Page.Height, region.Bottom);
        // Room for the numbers of lines that start at the very left.
        if (lines is not null) x0 -= MathF.Max(x1 - x0, y1 - y0) * 0.03f;
        float w = MathF.Max(8, x1 - x0), h = MathF.Max(8, y1 - y0);
        float scale = Math.Clamp(AiPictureSide / MathF.Max(w, h), 0.1f, 2.5f);

        var device = CanvasDevice.GetSharedDevice();
        var temps = new List<CanvasBitmap>();
        CanvasBitmap? Decode(byte[] png)
        {
            try
            {
                using var ms = new MemoryStream(png);
                var bmp = CanvasBitmap.LoadAsync(device, ms.AsRandomAccessStream()).AsTask().GetAwaiter().GetResult();
                temps.Add(bmp);
                return bmp;
            }
            catch { return null; }
        }

        // The renderer is shared by every page: swap its tape settings for this
        // one picture and put them back straight after (UI thread only).
        var (reveal, focus, missed) = (Renderer.IsTapeRevealed, Renderer.IsTapeFocused, Renderer.IsTapeMissed);
        try
        {
            var bg = _bgBitmap ?? (Page.BackgroundPng is { Length: > 0 } png ? Decode(png) : null);
            var images = new Dictionary<string, CanvasBitmap>(_imageCache);
            foreach (var img in Page.Images.Where(i => !images.ContainsKey(i.Id)))
                if (Decode(img.PngData) is { } bmp) images[img.Id] = bmp;

            using var target = new CanvasRenderTarget(device, MathF.Ceiling(w * scale), MathF.Ceiling(h * scale), 96f);
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(Colors.White);
                ds.Transform = Matrix3x2.CreateTranslation(-x0, -y0) * Matrix3x2.CreateScale(scale);
                if (tape == AiTape.Covered) Renderer.IsTapeRevealed = null;
                Renderer.IsTapeFocused = null;
                Renderer.IsTapeMissed = null;
                Renderer.HideTape = tape == AiTape.Seen;
                Renderer.DrawPage(ds, device, Page, PageTemplate, bg, images);
                if (lines is not null) DrawLineNumbers(ds, lines, new Bbox(x0, y0, w, h), scale);
            }
            using var ms = new MemoryStream();
            target.SaveAsync(ms.AsRandomAccessStream(), CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
            return ms.ToArray();
        }
        finally
        {
            Renderer.HideTape = false;
            (Renderer.IsTapeRevealed, Renderer.IsTapeFocused, Renderer.IsTapeMissed) = (reveal, focus, missed);
            foreach (var t in temps) t.Dispose();
        }
    }
}
