// File: TurnGate.cs  v2.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The turn gate for the status-bar ticker writes — checked when a write is APPLIED on
// the UI thread, not when the ticker enqueues it.
//
// The ticker runs on a timer thread, so its status-bar writes are queued to the main
// loop (IApplication.Invoke). EndTurn runs ON the UI thread (Program.cs EndBusyAsync →
// TuiTurnTeardown.RunOnUiAsync), where Invoke runs inline — so SetReady applies at once,
// while tick writes queued just before it are still waiting and land AFTER it, leaving
// the bar stuck on the live line. v1.0 checked the gate at enqueue time and so let those
// queued writes through; that was the bug it failed to fix.
//
// v2.0: Guard captures the current turn when the tick runs and returns an action that
// paints only if, at the moment it runs, that same turn is still open. A write from
// turn N that lands after End — or after turn N+1 began — paints nothing.
//
// No lock is held across the Invoke: Terminal.Gui 2.4.17's TimedEvents.RunTimers holds its
// queue lock while it runs the queued callbacks, so an Invoke from the timer thread waits
// for a running drain. v1.0 made that wait while holding the gate lock, which EndTurn —
// itself running inside the drain — then needed: a possible deadlock.

using System;

namespace DevMind
{
    /// <summary>
    /// Guards the turn-scoped status-bar writes against a ticker callback that outlives
    /// its turn. One instance per <see cref="TuiLoopCallbacks"/>.
    /// </summary>
    internal sealed class TurnGate
    {
        private readonly object _lock = new object();
        private int _turn;       // bumped by every Begin
        private bool _active;

        /// <summary>Open a new turn.</summary>
        public void Begin()
        {
            lock (_lock) { _turn++; _active = true; }
        }

        /// <summary>Close the turn. Call before the end-of-turn status writes (SetReady).</summary>
        public void End()
        {
            lock (_lock) { _active = false; }
        }

        /// <summary>True while a turn is open.</summary>
        public bool IsActive
        {
            get { lock (_lock) return _active; }
        }

        /// <summary>
        /// Capture the current turn now and return an action that runs
        /// <paramref name="paint"/> only if that turn is still open when the action runs.
        /// Marshal the returned action to the UI thread; the check happens there.
        /// </summary>
        public Action Guard(Action paint)
        {
            ArgumentNullException.ThrowIfNull(paint);
            int turn;
            lock (_lock) turn = _turn;
            return () =>
            {
                lock (_lock)
                {
                    if (_active && _turn == turn) paint();
                }
            };
        }
    }
}
