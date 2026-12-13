using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Windows.UI;
using YuNotes.Models;

namespace YuNotes.Services.Import;

/// <summary>
/// Decodes one GoodNotes stroke: an Apple LZ4 stream holding a "tpl" image, which is a
/// header, a signature naming the value types, then the values packed little-endian.
/// The signature tells the pens apart. All of them begin with a flag per node and two
/// float lists: where each piece starts, and its quadratic curves (control, end).
/// What follows those lists is the stroke's ready-made outline, curve by curve. It only
/// matters where the eraser bit into a stroke: there the outline is cut, and the widths
/// beside the curve no longer describe what is left.
/// </summary>
internal static class GoodNotesInk
{
    // GoodNotes measures in 1/132 inch, YuNotes in 1/150.
    public const float Scale = 150f / 132f;

    // A pen's nominal width is drawn slightly thinner: half a point per unit.
    public const float PenWidth = 11f / 12f;

    private const string Uniform     = "vuA(v)A(S(uu))A(S(uuuu))";
    private const string Pencil      = "vuA(v)A(S(uuuuu))A(S(uuuuuuuuuuu))";
    private const string Pressure    = "vA(v)A(u)A(u)A(v)A(v)";
    private const string PressureNew = "vuA(v)A(u)A(u)A(v)A(v)";

    private readonly record struct Node(float X, float Y, float R);

    /// <summary>
    /// The stroke's pieces in page coordinates: more than one when it was partly erased,
    /// none when only an empty shell is left (a shape, or a fully erased stroke).
    /// </summary>
    public static List<Stroke> Decode(ReadOnlySpan<byte> packed, Color color, bool highlighter, float dx, float dy)
    {
        var r = new Reader(AppleLz4.Decompress(packed));
        var signature = r.Header();
        bool pressure = signature.StartsWith(Pressure, StringComparison.Ordinal);
        bool pressureNew = signature.StartsWith(PressureNew, StringComparison.Ordinal);
        bool pencil = signature.StartsWith(Pencil, StringComparison.Ordinal);
        if (!pressure && !pressureNew && !pencil && !signature.StartsWith(Uniform, StringComparison.Ordinal))
            throw new InvalidDataException("Unknown GoodNotes pen: " + signature);

        r.UInt16();   // version
        float width = pressure ? 0 : r.Single();
        var flags = r.UInt16s();
        var starts = r.Floats(pencil ? 5 : pressure || pressureNew ? 1 : 2);
        var curves = r.Floats(pencil ? 11 : pressure || pressureNew ? 1 : 4);

        var outlines = pressureNew ? CutOutlines(ref r) : null;

        var strokes = new List<Stroke>();
        var piece = new List<Node>();
        int s = 0, c = 0, curveNo = 0;
        Node last = default;
        bool started = false;
        // What the eraser left of each curve it cut, with the curve's outline.
        var cuts = new List<(List<Node> Nodes, List<(float X, float Y)> Outline)>();

        void Finish()
        {
            if (piece.Count > 0)
                strokes.Add(ToStroke(piece, pressure || pressureNew ? null : width * PenWidth, color, highlighter, dx, dy));
            piece.Clear();
        }

        foreach (var f in flags)
        {
            bool curve = (f & 1) != 0;
            if (!curve)
            {
                Finish();
                last = new Node(At(starts, s), At(starts, s + 1), 0);
                if (pressure) { last = last with { R = At(starts, s + 2) }; s += (f & 4) != 0 ? 4 : 3; }
                else if (pressureNew)
                {
                    bool own = (f & 2) != 0;
                    last = last with { R = own ? At(starts, s + 2) : width };
                    s += own ? 3 : 2;
                }
                else s += pencil ? 5 : 2;
                piece.Add(last);
                started = true;
                continue;
            }

            if (!started) throw new InvalidDataException("GoodNotes stroke has a curve with no start.");
            Node ctl, end;
            if (pressure)
            {
                ctl = new Node(At(curves, c), At(curves, c + 1), At(curves, c + 2));
                end = new Node(At(curves, c + 3), At(curves, c + 4), At(curves, c + 5));
                // Bit 2: three more values (the pencil's tilt) follow.
                c += (f & 4) != 0 ? 9 : 6;
            }
            else if (pressureNew)
            {
                bool own = (f & 2) != 0;
                ctl = new Node(At(curves, c), At(curves, c + 1), own ? At(curves, c + 4) : width);
                end = new Node(At(curves, c + 2), At(curves, c + 3), own ? At(curves, c + 5) : width);
                c += own ? 6 : 4;
            }
            else if (pencil)
            {
                // A grain seed, then two nodes of x, y, azimuth, altitude, pressure.
                ctl = new Node(At(curves, c + 1), At(curves, c + 2), 0);
                end = new Node(At(curves, c + 6), At(curves, c + 7), 0);
                c += 11;
            }
            else
            {
                ctl = new Node(At(curves, c), At(curves, c + 1), 0);
                end = new Node(At(curves, c + 2), At(curves, c + 3), 0);
                c += 4;
            }
            // YuNotes smooths an even-width stroke through its points, but draws a
            // pressure stroke straight from point to point: that one needs more of them.
            if (outlines is not null && curveNo < outlines.Count && outlines[curveNo] is { Count: > 2 } cut)
            {
                if (piece.Count > 1) Finish();
                piece.Clear();
                var left = new List<Node> { last };
                Flatten(left, last, ctl, end, 0.01f, least: 16);
                FitInside(left, cut);
                if (left.Count > 0) cuts.Add((left, cut));
            }
            else
            {
                if (piece.Count == 0) piece.Add(last);
                Flatten(piece, last, ctl, end, pressure || pressureNew ? 0.06f : 0.35f);
            }
            last = end;
            curveNo++;
        }
        Finish();

        for (int i = 0; i < cuts.Count; i++)
        {
            // Where an outline covers the way between two neighbors, fill the gap. Joining
            // them into one stroke instead would fold it back on itself where they overlap.
            if (i > 0 && Enumerable.Range(1, 7).All(k => Covered(i, k / 8f)))
            {
                piece.Add(cuts[i - 1].Nodes[^1]);
                piece.Add(cuts[i].Nodes[0]);
                Finish();
            }
            piece.AddRange(cuts[i].Nodes);
            Finish();
        }
        return strokes;

        bool Covered(int i, float t)
        {
            Node a = cuts[i - 1].Nodes[^1], b = cuts[i].Nodes[0];
            float x = a.X + (b.X - a.X) * t, y = a.Y + (b.Y - a.Y) * t;
            return Clearance(x, y, cuts[i - 1].Outline) > 0 || Clearance(x, y, cuts[i].Outline) > 0;
        }
    }

    // The outline of each curve the eraser cut, as a polygon; null for an untouched one,
    // which is always cubic, arc, cubic, arc. Null altogether if it isn't understood.
    private static List<List<(float X, float Y)>?>? CutOutlines(ref Reader r)
    {
        const int move = 2, cubic = 4, arc = 5;
        var counts = r.UInt16s();
        var steps = r.UInt16s();
        float[] moves = r.Floats(1), lines = r.Floats(1), cubics = r.Floats(1), arcs = r.Floats(1);
        var backward = r.UInt16s();
        if (lines.Length > 0) return null;

        var all = new List<List<(float X, float Y)>?>();
        int at = 0, m = 0, c = 0, a = 0;
        foreach (var count in counts)
        {
            if (at + count > steps.Length) return null;
            var own = steps.AsSpan(at, count);
            at += count;
            bool whole = own.SequenceEqual(stackalloc ushort[] { move, cubic, arc, cubic, arc });
            var poly = new List<(float X, float Y)>();
            foreach (var step in own)
            {
                if (step == move && m + 2 <= moves.Length)
                {
                    poly.Add((moves[m], moves[m + 1]));
                    m += 2;
                }
                else if (step == cubic && c + 6 <= cubics.Length && poly.Count > 0)
                {
                    var p = poly[^1];
                    for (int i = 1; i <= 8; i++)
                    {
                        float t = i / 8f, u = 1 - t;
                        poly.Add((u * u * u * p.X + 3 * u * u * t * cubics[c] + 3 * u * t * t * cubics[c + 2] + t * t * t * cubics[c + 4],
                                  u * u * u * p.Y + 3 * u * u * t * cubics[c + 1] + 3 * u * t * t * cubics[c + 3] + t * t * t * cubics[c + 5]));
                    }
                    c += 6;
                }
                else if (step == arc && a + 5 <= arcs.Length && a / 5 < backward.Length)
                {
                    // Center, radius, from angle, to angle.
                    float sweep = (arcs[a + 4] - arcs[a + 3]) % MathF.Tau;
                    if (!float.IsFinite(sweep)) return null;
                    if (backward[a / 5] != 0) { if (sweep > 0) sweep -= MathF.Tau; }
                    else if (sweep < 0) sweep += MathF.Tau;
                    for (int i = 1; i <= 12; i++)
                    {
                        float angle = arcs[a + 3] + sweep * i / 12;
                        poly.Add((arcs[a] + arcs[a + 2] * MathF.Cos(angle), arcs[a + 1] + arcs[a + 2] * MathF.Sin(angle)));
                    }
                    a += 5;
                }
                else return null;
            }
            all.Add(whole ? null : poly);
        }
        return all;
    }

    // How far a point inside the outline is from its edge; 0 outside it.
    private static float Clearance(float x, float y, List<(float X, float Y)> outline)
    {
        float nearest = float.MaxValue;
        bool inside = false;
        for (int k = 0, j = outline.Count - 1; k < outline.Count; j = k++)
        {
            var (p, q) = (outline[j], outline[k]);
            float dx = q.X - p.X, dy = q.Y - p.Y, len = dx * dx + dy * dy;
            float t = len > 0 ? Math.Clamp(((x - p.X) * dx + (y - p.Y) * dy) / len, 0, 1) : 0;
            float ex = p.X + t * dx - x, ey = p.Y + t * dy - y;
            nearest = MathF.Min(nearest, MathF.Sqrt(ex * ex + ey * ey));
            if (p.Y > y != q.Y > y && x < p.X + (y - p.Y) / dy * dx) inside = !inside;
        }
        return inside ? nearest : 0;
    }

    // Gives each node the widest half-width that stays inside the outline, and drops the
    // ends that add nothing: those whose circle lies within a neighbor's.
    private static void FitInside(List<Node> nodes, List<(float X, float Y)> outline)
    {
        for (int i = 0; i < nodes.Count; i++)
            nodes[i] = nodes[i] with { R = Clearance(nodes[i].X, nodes[i].Y, outline) };
        for (int end = 0; end < 2; end++, nodes.Reverse())
        {
            int drop = 0;
            for (int i = 1; i < nodes.Count; i++)
                if (Within(nodes[drop], nodes[i])) drop = i;
            nodes.RemoveRange(0, drop);
        }
        nodes.RemoveAll(n => n.R <= 0);
        static bool Within(Node a, Node b)
            => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)) + a.R <= b.R + 0.05f;
    }

    private static void Flatten(List<Node> into, Node a, Node ctl, Node b, float tolerance, int least = 1)
    {
        // How far a quadratic strays from n straight steps: |a - 2c + b| / 8n².
        float bend = MathF.Sqrt(Sq(a.X - 2 * ctl.X + b.X) + Sq(a.Y - 2 * ctl.Y + b.Y));
        float steps = MathF.Ceiling(MathF.Sqrt(bend / (8 * tolerance)));
        int n = steps > least ? (int)Math.Min(steps, 64) : least;
        for (int i = 1; i <= n; i++)
        {
            float t = (float)i / n, u = 1 - t, wa = u * u, wc = 2 * u * t, wb = t * t;
            into.Add(new Node(wa * a.X + wc * ctl.X + wb * b.X, wa * a.Y + wc * ctl.Y + wb * b.Y,
                              wa * a.R + wc * ctl.R + wb * b.R));
        }
        static float Sq(float v) => v * v;
    }

    // width null: each node has its own half-width.
    private static Stroke ToStroke(List<Node> nodes, float? width, Color color, bool highlighter, float dx, float dy)
    {
        if (nodes.Any(n => !float.IsFinite(n.X + dx) || !float.IsFinite(n.Y + dy) || !float.IsFinite(n.R + (width ?? 0))))
            throw new InvalidDataException("GoodNotes stroke has impossible coordinates.");
        // A tap is a curve that never leaves its start.
        if (nodes.All(n => MathF.Abs(n.X - nodes[0].X) < 0.01f && MathF.Abs(n.Y - nodes[0].Y) < 0.01f))
            nodes.RemoveRange(1, nodes.Count - 1);

        float widest = nodes.Max(n => n.R);
        bool varies = width is null && widest > 0;
        var stroke = new Stroke
        {
            Kind = highlighter ? StrokeKind.Highlighter : StrokeKind.Pen,
            Color = color,
            Width = MathF.Max(0.3f, (width ?? 2 * widest) * Scale),
            PressureMode = varies,
        };
        foreach (var n in nodes)
            stroke.Points.Add(new InkPoint((n.X + dx) * Scale, (n.Y + dy) * Scale, varies ? n.R / widest : 1f));
        return stroke;
    }

    private static float At(float[] values, int i)
        => i < values.Length ? values[i] : throw new InvalidDataException("GoodNotes stroke ends early.");

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _d;
        private int _at;

        public Reader(ReadOnlySpan<byte> d) { _d = d; _at = 0; }

        public string Header()
        {
            if (_d.Length < 9 || !_d[..4].SequenceEqual("tpl\0"u8)) throw new InvalidDataException("Not GoodNotes ink.");
            int len = _d[8..].IndexOf((byte)0);
            if (len < 0) throw new InvalidDataException("Not GoodNotes ink.");
            _at = 8 + len + 1;
            return Encoding.ASCII.GetString(_d.Slice(8, len));
        }

        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(1, 2));
        public float Single() => BinaryPrimitives.ReadSingleLittleEndian(Take(1, 4));

        public ushort[] UInt16s()
        {
            uint n = Count();
            var d = Take(n, 2);
            var v = new ushort[n];
            for (int i = 0; i < v.Length; i++) v[i] = BinaryPrimitives.ReadUInt16LittleEndian(d[(i * 2)..]);
            return v;
        }

        // A list of items of `each` floats, as one flat array.
        public float[] Floats(int each)
        {
            uint n = Count();
            var d = Take(n, 4 * each);
            var v = new float[n * each];
            for (int i = 0; i < v.Length; i++) v[i] = BinaryPrimitives.ReadSingleLittleEndian(d[(i * 4)..]);
            return v;
        }

        private uint Count() => BinaryPrimitives.ReadUInt32LittleEndian(Take(1, 4));

        private ReadOnlySpan<byte> Take(uint n, int size)
        {
            long bytes = (long)n * size;
            if (bytes > _d.Length - _at) throw new InvalidDataException("GoodNotes ink ends early.");
            _at += (int)bytes;
            return _d.Slice(_at - (int)bytes, (int)bytes);
        }
    }
}
