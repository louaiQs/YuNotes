using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CSharpMath.Atom;
using CSharpMath.Rendering.FrontEnd;

namespace YuNotes.Services.Ai;

/// <summary>A typeset formula: its outline as path data ("M… L… Z", filled
/// nonzero) with the top left corner at 0,0, where its baseline lies, and how much
/// of it on each side is only room for letters that lean out.</summary>
public sealed record MathDrawing(double Width, double Height, double Baseline, double Air, string Path);

/// <summary>Typesets LaTeX maths with CSharpMath. It only makes outlines, so the
/// panel and the note page can both draw them sharply at any zoom.</summary>
public static class AiMath
{
    private static readonly object Gate = new();
    private static readonly Dictionary<(string, double, bool), MathDrawing?> Known = new();

    /// <summary>Null when the formula can't be typeset; show AiLatex.ToText instead.</summary>
    public static MathDrawing? Draw(string latex, double fontSize, bool display)
    {
        lock (Gate)
        {
            var key = (latex, fontSize, display);
            if (Known.TryGetValue(key, out var known)) return known;
            if (Known.Count > 400) Known.Clear();
            return Known[key] = Typeset(AiLatex.Simplify(latex), fontSize, display);
        }
    }

    /// <summary>A formula on a line of its own, broken over several lines when it
    /// is too wide and that helps. It can still be wider than asked for.</summary>
    public static MathDrawing? Fit(string latex, double fontSize, double width)
    {
        var d = Draw(latex, fontSize, display: true);
        if (d is null) return null;
        foreach (var lines in AiLatex.BreakLines(latex))
        {
            if (d.Width <= width) break;
            if (Draw(lines, fontSize, display: true) is { } narrower && narrower.Width < d.Width) d = narrower;
        }
        return d;
    }

    private static MathDrawing? Typeset(string latex, double fontSize, bool display)
    {
        try
        {
            var p = new Painter { FontSize = (float)fontSize, LineStyle = display ? LineStyle.Display : LineStyle.Text, DisplayErrorInline = false, LaTeX = latex };
            if (p.ErrorMessage is not null) return null;
            var box = p.Measure(float.NaN);
            if (!(box.Width > 0 && box.Height > 0) || box.Width > 20000) return null;
            // Slanted letters and big signs can reach a little past their own box.
            float air = (float)Math.Ceiling(fontSize * 0.08);
            var canvas = new Outline();
            p.Draw(canvas, air - box.X, air - box.Y);
            return canvas.Data.Length == 0 ? null
                // CSharpMath leaves the indent of a continued line out of the width.
                : new MathDrawing(Math.Max(box.Width + 2 * air, canvas.Right + air), box.Height + 2 * air, air - box.Y, air, canvas.Data.ToString());
        }
        catch (Exception) { return null; }   // a formula it can't handle is shown as text
    }

    private sealed class Painter : MathPainter<Outline, Color>
    {
        public override Color WrapColor(Color color) => color;
        public override Color UnwrapColor(Color color) => color;
        public override ICanvas WrapCanvas(Outline canvas) => canvas;
    }

    // Writes everything down as one path. Colours are left out: a formula is
    // always in the colour of the text around it.
    private sealed class Outline : ICanvas
    {
        public readonly StringBuilder Data = new();
        public float Right;   // how far the drawing reaches
        private (float Sx, float Sy, float Dx, float Dy) _at = (1, 1, 0, 0);
        private readonly Stack<(float, float, float, float)> _saved = new();

        public float Width => 0;
        public float Height => 0;
        public Color DefaultColor { get; set; }
        public Color? CurrentColor { get; set; }
        public PaintStyle CurrentStyle { get; set; }

        public void Save() => _saved.Push(_at);
        public void Restore() => _at = _saved.Pop();
        public void Translate(float dx, float dy) => _at = (_at.Sx, _at.Sy, _at.Dx + dx * _at.Sx, _at.Dy + dy * _at.Sy);
        public void Scale(float sx, float sy) => _at = (_at.Sx * sx, _at.Sy * sy, _at.Dx, _at.Dy);

        public void Add(char command, params float[] xy)
        {
            Data.Append(command);
            for (int i = 0; i + 1 < xy.Length; i += 2)
            {
                Right = Math.Max(Right, xy[i] * _at.Sx + _at.Dx);
                Data.Append(i == 0 ? "" : " ")
                    .Append((xy[i] * _at.Sx + _at.Dx).ToString("0.###", CultureInfo.InvariantCulture)).Append(',')
                    .Append((xy[i + 1] * _at.Sy + _at.Dy).ToString("0.###", CultureInfo.InvariantCulture));
            }
        }

        public CSharpMath.Rendering.FrontEnd.Path StartNewPath() => new Glyph(this);

        public void DrawLine(float x1, float y1, float x2, float y2, float thickness)
        {
            float dx = x2 - x1, dy = y2 - y1, len = MathF.Sqrt(dx * dx + dy * dy);
            if (len <= 0) return;
            float nx = -dy / len * thickness / 2, ny = dx / len * thickness / 2;
            // The same way round as the letters, so where they overlap nothing is cut out.
            Add('M', x1 - nx, y1 - ny); Add('L', x2 - nx, y2 - ny, x2 + nx, y2 + ny, x1 + nx, y1 + ny);
            Data.Append('Z');
        }

        public void FillRect(float left, float top, float width, float height) { }     // coloured backgrounds only
        public void StrokeRect(float left, float top, float width, float height) { }   // debug boxes only
    }

    private sealed class Glyph : CSharpMath.Rendering.FrontEnd.Path
    {
        private readonly Outline _o;
        public Glyph(Outline o) => _o = o;
        public override Color? Foreground { get; set; }
        public override void MoveTo(float x0, float y0) => _o.Add('M', x0, y0);
        public override void LineTo(float x1, float y1) => _o.Add('L', x1, y1);
        public override void Curve3(float x1, float y1, float x2, float y2) => _o.Add('Q', x1, y1, x2, y2);
        public override void Curve4(float x1, float y1, float x2, float y2, float x3, float y3) => _o.Add('C', x1, y1, x2, y2, x3, y3);
        // Also called before the first outline, when there is nothing to close.
        public override void CloseContour() { if (_o.Data.Length > 0 && _o.Data[^1] != 'Z') _o.Data.Append('Z'); }
        public override void Dispose() { }
    }
}
