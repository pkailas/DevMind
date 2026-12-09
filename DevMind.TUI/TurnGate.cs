// File: TurnGate.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The turn-active gate for the status-bar ticker writes.
//
// System.Threading.Timer.Dispose() does not wait for a callback that is already
// running, so a Tick that read its snapshot before EndTurn's Stop can still reach
// the status bar AFTER EndTurn published "Ready" — and nothing repaints afterwards,
// leaving the bar stuck on the live line ("Answering ...", or the older fallback
// "Generating..."). The gate closes that race: every status-bar write from a tick
// goes through TryPaint, which runs the writes only while a turn is active AND
// while holding the same lock EndTurn takes to close the turn. Because the status
// bar marshals its mutators through IApplication.Invoke in strict FIFO order, any
// write enqueued before EndTurn's SetReady is dequeued before it, and any write
// after the gate is closed never happens at all.

using System;

namespace DevMind
{
    /// <summary>
    /// Guards the turn-scoped status-bar writes against a ticker callback that
    /// outlives its turn. One instance per <see cref="TuiLoopCallbacks"/>. The gate
    /// has its own lock, so Begin/End and TryPaint are mutually exclusive with each
    /// other; TuiLoopCallbacks also calls Begin/End under its ticker lock.
    /// </summary>
    internal sealed class TurnGate
    {
        private readonly object _lock = new object();
        private bool _active;

        /// <summary>Open a turn: ticks may paint from this point on.</summary>
        public void Begin()
        {
            lock (_lock) { _active = true; }
        }

        /// <summary>
        /// Close the turn. Must be called BEFORE the end-of-turn status writes
        /// (SetReady and friends) so a concurrent Tick either painted before this
        /// call — and its Invoke work is FIFO-ordered ahead of those writes — or
        /// sees the closed gate and paints nothing.
        /// </summary>
        public void End()
        {
            lock (_lock) { _active = false; }
        }

        /// <summary>True while a turn is open (under the gate's lock).</summary>
        public bool IsActive
        {
            get { lock (_lock) return _active; }
        }

        /// <summary>
        /// Run <paramref name="paint"/> under the gate's lock iff a turn is open.
        /// The action should only enqueue work (the status bar marshals via
        /// IApplication.Invoke), so holding the lock here is cheap and cannot
        /// deadlock against the UI thread.
        /// </summary>
        public void TryPaint(Action paint)
        {
            ArgumentNullException.ThrowIfNull(paint);
            lock (_lock)
            {
                if (_active) paint();
            }
        }
    }
}