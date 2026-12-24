using System;
using System.Collections.Generic;
using System.Numerics;
using YuNotes.Models;

namespace YuNotes.Input;

public enum TouchGestureState
{
    Idle,
    Drawing,
    Navigation,
    Cooldown
}

public enum TouchPressOutcome
{
    PassThrough,
    BeginSingleTouchDraw,
    EnterNavigation,
    Ignore
}

public enum TouchReleaseOutcome
{
    None,
    EndSingleTouchDraw,
    EnterCooldown,
    ResetToIdle
}

/// <summary>
/// Snapshot of the ScrollViewer geometry in viewport DIPs used to anchor
/// two-finger pan and pinch-zoom calculations without layout feedback loops.
/// </summary>
public readonly record struct TouchViewportSnapshot(
    double HorizontalOffset,
    double VerticalOffset,
    double ZoomFactor,
    double ViewportWidth,
    double ViewportHeight,
    double ExtentWidth,
    double ExtentHeight,
    double ContentOriginX,
    double ContentOriginY,
    double MinZoom,
    double MaxZoom,
    double MaxUnzoomedBottom);

public readonly record struct TouchViewportCommand(
    double HorizontalOffset,
    double VerticalOffset,
    float ZoomFactor);

/// <summary>
/// Dedicated input-mode abstraction and multi-touch state machine for
/// Capacitive Stylus Mode:
///   - Standard Mode: touch passes through to the ScrollViewer as before.
///   - Capacitive Stylus Mode: a single touch draws with the active tool; two
///     simultaneous touches cancel drawing and smoothly pan/pinch-zoom; lifting
///     one finger after navigation stays in Cooldown until all touches lift so
///     no accidental mark is ever created.
/// </summary>
public sealed class TouchInputController
{
    private const double MinPinchDistance = 10.0;

    private readonly AppSettings _settings;
    private readonly Dictionary<uint, Vector2> _contacts = new();
    private readonly HashSet<uint> _activePenIds = new();

    private TouchInputMode _lastObservedMode;
    private uint? _drawingPointerId;
    private uint? _navId1;
    private uint? _navId2;

    private bool _hasAnchor;
    private bool _hasZoomAnchor;
    private double _anchorZoom = 1.0;
    private double _anchorDistance;
    private double _anchorContentX;
    private double _anchorContentY;
    private double _unzoomedExtentW;
    private double _unzoomedExtentH;

    public TouchInputController(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _lastObservedMode = settings.TouchInputMode;
    }

    public TouchInputMode Mode => _settings.TouchInputMode;
    public bool IsCapacitiveMode => _settings.TouchInputMode == TouchInputMode.CapacitiveStylus;
    public TouchGestureState State { get; private set; } = TouchGestureState.Idle;
    public uint? DrawingPointerId => _drawingPointerId;
    public int ActiveTouchCount => _contacts.Count;
    public bool HasActivePen => _activePenIds.Count > 0;
    public IReadOnlyCollection<uint> ActiveTouchIds => _contacts.Keys;

    public bool IsTrackingTouch(uint pointerId) => _contacts.ContainsKey(pointerId);

    /// <summary>
    /// Detects live mode switches in settings and clears any in-flight touch
    /// gesture state. Returns true if the mode changed.
    /// </summary>
    public bool SyncMode()
    {
        var current = _settings.TouchInputMode;
        if (current == _lastObservedMode) return false;
        _lastObservedMode = current;
        Reset();
        return true;
    }

    public void OnPenPressed(uint pointerId) => _activePenIds.Add(pointerId);
    public void OnPenEnded(uint pointerId) => _activePenIds.Remove(pointerId);

    /// <summary>
    /// Whether a new touch press on a PageCanvas should be routed to the active
    /// drawing/editing tool instead of being rejected or passed to ScrollViewer.
    /// </summary>
    public bool CanBeginPageTouch(uint pointerId, bool editingSuspended, bool palmAccepted)
    {
        SyncMode();
        if (!IsCapacitiveMode || editingSuspended || HasActivePen || !palmAccepted) return false;
        if (State != TouchGestureState.Idle) return false;
        if (_contacts.Count == 0) return true;
        return _contacts.Count == 1 && _contacts.ContainsKey(pointerId);
    }

    public TouchPressOutcome OnTouchPressed(
        uint pointerId,
        Vector2 viewportPos,
        bool editingSuspended,
        bool palmAccepted,
        bool allowSingleTouchDraw,
        TouchViewportSnapshot? viewport)
    {
        SyncMode();
        if (!IsCapacitiveMode || editingSuspended)
            return TouchPressOutcome.PassThrough;

        // Active digital pen always keeps priority over touch (even in capacitive mode).
        if (HasActivePen)
            return TouchPressOutcome.Ignore;

        _contacts[pointerId] = viewportPos;

        if (_contacts.Count == 1)
        {
            if (State == TouchGestureState.Idle && allowSingleTouchDraw && palmAccepted)
            {
                State = TouchGestureState.Drawing;
                _drawingPointerId = pointerId;
                return TouchPressOutcome.BeginSingleTouchDraw;
            }
            return TouchPressOutcome.Ignore;
        }

        // Two or more simultaneous touch contacts: navigation always wins.
        if (State != TouchGestureState.Navigation)
        {
            _drawingPointerId = null;
            State = TouchGestureState.Navigation;
            BeginNavigationAnchor(viewport);
            return TouchPressOutcome.EnterNavigation;
        }

        return TouchPressOutcome.Ignore;
    }

    /// <summary>
    /// Records that a PageCanvas claimed this touch contact for drawing/editing
    /// (called right after PageCanvas accepts a touch press so ordering stays
    /// consistent with WinUI bottom-up event bubbling).
    /// </summary>
    public void RecordDrawingContact(uint pointerId, Vector2 viewportPos)
    {
        _contacts[pointerId] = viewportPos;
        State = TouchGestureState.Drawing;
        _drawingPointerId = pointerId;
    }

    public bool OnTouchMoved(
        uint pointerId,
        Vector2 viewportPos,
        TouchViewportSnapshot viewport,
        bool zoomLocked,
        out TouchViewportCommand? command)
    {
        command = null;
        if (SyncMode()) return false;
        if (!_contacts.ContainsKey(pointerId)) return false;

        _contacts[pointerId] = viewportPos;

        if (State != TouchGestureState.Navigation || _contacts.Count < 2)
            return false;

        if (_navId1 is not uint id1 || !_contacts.ContainsKey(id1)
            || _navId2 is not uint id2 || !_contacts.ContainsKey(id2)
            || !_hasAnchor)
        {
            BeginNavigationAnchor(viewport);
            return false;
        }

        var p1 = _contacts[id1];
        var p2 = _contacts[id2];
        var mid = (p1 + p2) * 0.5f;
        double dist = Vector2.Distance(p1, p2);

        if (!_hasZoomAnchor && dist >= MinPinchDistance)
        {
            AnchorAt(mid, dist, viewport, lockZoomAnchor: true);
            return false;
        }

        double targetZ = _anchorZoom;
        if (!zoomLocked && _hasZoomAnchor && _anchorDistance >= MinPinchDistance && dist >= MinPinchDistance * 0.5)
        {
            double unclampedZ = _anchorZoom * (dist / _anchorDistance);
            targetZ = Math.Clamp(unclampedZ, viewport.MinZoom, viewport.MaxZoom);
        }
        else if (zoomLocked)
        {
            targetZ = viewport.ZoomFactor > 0 ? viewport.ZoomFactor : _anchorZoom;
        }

        double newExtentW = _unzoomedExtentW * targetZ;
        double newExtentH = _unzoomedExtentH * targetZ;
        double maxH = Math.Max(0.0, newExtentW - viewport.ViewportWidth);
        double effectiveExtentH = double.IsFinite(viewport.MaxUnzoomedBottom)
            ? Math.Min(newExtentH, viewport.MaxUnzoomedBottom * targetZ)
            : newExtentH;
        double maxV = Math.Max(0.0, Math.Max(effectiveExtentH - viewport.ViewportHeight, viewport.VerticalOffset));

        double rawH = _anchorContentX * targetZ - mid.X;
        double rawV = _anchorContentY * targetZ - mid.Y;
        double targetH = Math.Clamp(rawH, 0.0, maxH);
        double targetV = Math.Clamp(rawV, 0.0, maxV);

        command = new TouchViewportCommand(targetH, targetV, (float)targetZ);
        return true;
    }

    public TouchReleaseOutcome OnTouchEnded(uint pointerId, TouchViewportSnapshot? viewport = null)
    {
        if (!_contacts.Remove(pointerId))
            return TouchReleaseOutcome.None;

        if (_contacts.Count == 0)
        {
            bool wasDrawing = State == TouchGestureState.Drawing && _drawingPointerId == pointerId;
            ResetTouchState();
            return wasDrawing ? TouchReleaseOutcome.EndSingleTouchDraw : TouchReleaseOutcome.ResetToIdle;
        }

        if (State == TouchGestureState.Navigation)
        {
            if (_contacts.Count >= 2)
            {
                // E.g. 3rd finger lifted or one of the two primary fingers lifted while 2+ remain.
                if (pointerId == _navId1 || pointerId == _navId2)
                    BeginNavigationAnchor(viewport);
                return TouchReleaseOutcome.None;
            }

            // Dropped from 2+ contacts to 1: enter Cooldown so the remaining
            // finger never resumes drawing or accidentally creates a mark.
            ClearNavigationAnchor();
            State = TouchGestureState.Cooldown;
            return TouchReleaseOutcome.EnterCooldown;
        }

        if (State == TouchGestureState.Drawing && _drawingPointerId == pointerId)
        {
            _drawingPointerId = null;
            State = TouchGestureState.Cooldown;
            return TouchReleaseOutcome.EndSingleTouchDraw;
        }

        return TouchReleaseOutcome.None;
    }

    public void UpdateViewportAnchor(TouchViewportSnapshot viewport)
    {
        if (State == TouchGestureState.Navigation && _contacts.Count >= 2)
            BeginNavigationAnchor(viewport);
    }

    public void Reset()
    {
        _activePenIds.Clear();
        ResetTouchState();
    }

    public void ResetTouchState()
    {
        _contacts.Clear();
        _drawingPointerId = null;
        ClearNavigationAnchor();
        State = TouchGestureState.Idle;
    }

    private void ClearNavigationAnchor()
    {
        _navId1 = null;
        _navId2 = null;
        _hasAnchor = false;
        _hasZoomAnchor = false;
    }

    private void BeginNavigationAnchor(TouchViewportSnapshot? viewport)
    {
        _navId1 = null;
        _navId2 = null;
        _hasAnchor = false;
        _hasZoomAnchor = false;

        foreach (var id in _contacts.Keys)
        {
            if (_navId1 is null) _navId1 = id;
            else if (_navId2 is null) { _navId2 = id; break; }
        }

        if (_navId1 is not uint id1 || _navId2 is not uint id2 || viewport is not { } vp)
            return;

        var p1 = _contacts[id1];
        var p2 = _contacts[id2];
        var mid = (p1 + p2) * 0.5f;
        double dist = Vector2.Distance(p1, p2);
        AnchorAt(mid, dist, vp, lockZoomAnchor: dist >= MinPinchDistance);
    }

    private void AnchorAt(Vector2 midpoint, double distance, TouchViewportSnapshot vp, bool lockZoomAnchor)
    {
        double z = vp.ZoomFactor > 0 ? vp.ZoomFactor : 1.0;
        _anchorZoom = z;
        _anchorDistance = distance;
        _hasZoomAnchor = lockZoomAnchor;
        _anchorContentX = (midpoint.X - vp.ContentOriginX) / z;
        _anchorContentY = (midpoint.Y - vp.ContentOriginY) / z;
        _unzoomedExtentW = vp.ExtentWidth / z;
        _unzoomedExtentH = vp.ExtentHeight / z;
        _hasAnchor = true;
    }
}
