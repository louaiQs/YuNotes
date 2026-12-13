using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace YuNotes.Services;

/// <summary>
/// Keeps a note that crashes the handwriting engine from crashing YuNotes at every start.
/// The note being read is named in a marker file; a marker found at the next start means
/// YuNotes ended in the middle of it. That may just be a forced close or a shutdown, so a
/// note is skipped only after it happened twice in a row. Closing normally clears the
/// marker and counts for nothing.
/// </summary>
public sealed class HandwritingCrashGuard
{
    private const int FailuresToSkip = 2;

    private static readonly object s_gate = new();
    private static string? s_marker;   // the marker this process has written, if any
    private static bool s_closing;

    private readonly string _dir;
    private readonly List<string> _failures = new();   // a path per time, so twice in a row is two lines
    private string Marker => Path.Combine(_dir, "reading-handwriting.txt");
    private string FailureFile => Path.Combine(_dir, "skip-handwriting.txt");

    public HandwritingCrashGuard(string dir) => _dir = dir;

    /// <summary>Reads what earlier runs left. Returns the note the last run ended in, if any.</summary>
    public string? Load()
    {
        string? interrupted = null;
        _failures.Clear();
        if (File.Exists(FailureFile))
            _failures.AddRange(File.ReadAllLines(FailureFile).Select(l => l.Trim()).Where(l => l.Length > 0));
        if (File.Exists(Marker))
        {
            var path = File.ReadAllText(Marker).Trim();
            if (path.Length > 0)
            {
                interrupted = path;
                _failures.Add(path);
                File.WriteAllLines(FailureFile, _failures);
            }
            File.Delete(Marker);
        }
        return interrupted;
    }

    public bool ShouldSkip(string path) => _failures.Count(f => Same(f, path)) >= FailuresToSkip;

    public void Begin(string path)
    {
        lock (s_gate)
        {
            if (s_closing) return;
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Marker, path);
            s_marker = Marker;
        }
    }

    // The engine got through the note (or failed in a way YuNotes survived).
    public void End(string path)
    {
        lock (s_gate)
        {
            File.Delete(Marker);
            s_marker = null;
        }
        if (_failures.RemoveAll(f => Same(f, path)) > 0) File.WriteAllLines(FailureFile, _failures);
    }

    /// <summary>
    /// YuNotes is closing normally: whatever is being read is not to blame. Does nothing in
    /// a process that isn't reading, such as a second launch handing over to the first.
    /// </summary>
    public static void Closing()
    {
        lock (s_gate)
        {
            s_closing = true;
            try { if (s_marker is not null) File.Delete(s_marker); } catch { }
            s_marker = null;
        }
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
