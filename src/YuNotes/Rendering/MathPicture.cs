using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using YuNotes.Models;
using YuNotes.Services.Ai;

namespace YuNotes.Rendering;

/// <summary>A typeset formula as a picture for a page: black on clear, with
/// enough pixels to stay sharp when zoomed in or printed.</summary>
internal static class MathPicture
{
    // Pixels for the font size: about three screen pixels for each one on a page
    // shown whole. Many more would look rough when shrunk.
    private const float FontPixels = 64f, MaxSide = 8000f;

    /// <summary>The formula, over several lines or smaller if it is wider than
    /// `maxWidth`. Null when it can't be typeset.</summary>
    public static ImageElement? Make(string latex, double fontSize, double maxWidth)
    {
        var d = AiMath.Fit(latex, fontSize, maxWidth);
        if (d is null) return null;
        double scale = Math.Min(1, maxWidth / d.Width);
        try { return new ImageElement { Width = d.Width * scale, Height = d.Height * scale, PngData = Png(d, FontPixels / (float)fontSize) }; }
        catch (Exception ex) { App.LogError(ex, "Formula picture"); return null; }
    }

    private static byte[] Png(MathDrawing d, float pixelsPerUnit)
    {
        var device = CanvasDevice.GetSharedDevice();
        float scale = MathF.Min(pixelsPerUnit, MaxSide / (float)Math.Max(d.Width, d.Height));
        using var outline = Outline(device, d.Path);
        using var target = new CanvasRenderTarget(device, MathF.Ceiling((float)d.Width * scale), MathF.Ceiling((float)d.Height * scale), 96f);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.Transparent);
            ds.Transform = Matrix3x2.CreateScale(scale);
            ds.FillGeometry(outline, Microsoft.UI.Colors.Black);
        }
        using var ms = new MemoryStream();
        target.SaveAsync(ms.AsRandomAccessStream(), CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
        return ms.ToArray();
    }

    // Reads the path data AiMath writes: M, L, Q and C with "x,y" points, and Z.
    private static CanvasGeometry Outline(CanvasDevice device, string path)
    {
        using var b = new CanvasPathBuilder(device);
        b.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        bool open = false;
        for (int i = 0; i < path.Length;)
        {
            char command = path[i++];
            int end = i;
            while (end < path.Length && !char.IsLetter(path[end])) end++;
            var points = path[i..end].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            i = end;
            Vector2 At(int n)
            {
                var xy = points[n].Split(',');
                return new Vector2(float.Parse(xy[0], CultureInfo.InvariantCulture), float.Parse(xy[1], CultureInfo.InvariantCulture));
            }
            switch (command)
            {
                case 'M':
                    if (open) b.EndFigure(CanvasFigureLoop.Closed);
                    b.BeginFigure(At(0));
                    open = true;
                    break;
                case 'L':
                    for (int n = 0; n < points.Length; n++) b.AddLine(At(n));
                    break;
                case 'Q': b.AddQuadraticBezier(At(0), At(1)); break;
                case 'C': b.AddCubicBezier(At(0), At(1), At(2)); break;
                case 'Z':
                    if (open) b.EndFigure(CanvasFigureLoop.Closed);
                    open = false;
                    break;
            }
        }
        if (open) b.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(b);
    }
}
