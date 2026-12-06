using System;
using System.Collections.Generic;
using System.Linq;

namespace FlydigiHapticsGuard
{
    // The watchdog's re-arm rules. Tick() calls them in priority order once per poll. A rule that keeps a
    // counter updates it on every poll, and returns the reason to re-arm now (or null).
    partial class Guard
    {
        // What one watchdog poll sees; read once by ReadPoll() and shared by the rules.
        internal class Poll
        {
            public DateTime Now;
            public XHapticsStatus St;
            public bool HaveDevice;
            public string DeviceId;      // Windows default playback device
            public float SystemPeak;     // its peak meter
            public bool WebAttached;     // the Space Station page is connected to the engine
            public string NativeGame;    // a running game that drives the haptics itself (only looked up while idle)
            public bool Idle;            // session Idle, or capture and output both stopped
            public bool Awake;           // controller connected and haptics not asleep: audio levels mean something
            public double SinceKick;     // seconds since the last re-arm or source switch
            public bool Broken;          // rule 1, set by EngineBroken()
        }

        // set while the default output device is held by an exclusive-mode / ASIO player
        bool exclusiveHold;
        DateTime nextExclusiveProbe = DateTime.MinValue;

        // a game with native haptics support (e.g. Phantom Blade Zero) is running: the engine idles on purpose
        const int NativeGameCheckSec = 5;
        volatile string nativeGame;
        DateTime nextNativeCheck = DateTime.MinValue;

        // A controller reconnect or a new default playback device needs no rule: engine 5.0.2.4+ recovers from
        // both by itself, and if it does not, rules 1 and 3 catch the result. The device change is only logged.
        void LogDeviceChange(Poll p)
        {
            if (!p.HaveDevice || p.DeviceId == defaultDeviceId) return;
            Log.Write("default output changed: " + defaultDeviceId + " -> " + p.DeviceId);
            defaultDeviceId = p.DeviceId;
        }

        // 1) the engine says the pipeline is down or errored; brokenSince tracks for how long.
        // An Idle session without errors is also what the engine shows while the Space Station page holds the
        // controller lease (mapping, firmware, screen upload), so Idle only counts as broken when no web client
        // is attached and earlier re-arms did not bounce straight back to Idle. While a native haptics game runs
        // it owns the controller's realtime output, so the engine's "realtime mode configuration failed" error
        // is expected then too.
        internal bool EngineBroken(Poll p)
        {
            var st = p.St;
            if (st.Running && st.CaptureRunning && st.OutputRunning) idleBounces = 0;
            if (lastKickWasIdle && p.SinceKick > 15) lastKickWasIdle = false;
            if (lastKickWasIdle && p.SinceKick >= 4 && p.Idle) { idleBounces++; lastKickWasIdle = false; }

            bool nativeHold = p.Idle && p.NativeGame != null;
            bool idleOnPurpose = p.Idle && (p.WebAttached || nativeHold || idleBounces >= Settings.MaxIdleBounces);
            bool broken = st.HidConnected && !st.HidPaused && !st.PausedSession && !nativeHold &&
                          (st.HasError || ((!st.CaptureRunning || !st.OutputRunning) && !idleOnPurpose));
            if (!broken) brokenSince = DateTime.MaxValue;
            else if (brokenSince == DateTime.MaxValue) brokenSince = p.Now;
            return broken;
        }

        // 1b) the output device is held by an exclusive-mode / ASIO player (TIDAL "Exclusive Mode", foobar2000
        // WASAPI exclusive...): re-arming is useless until it lets go, so wait, then re-arm once.
        // Returns true when it re-armed.
        bool WaitForExclusivePlayer(Poll p)
        {
            if ((p.Broken || exclusiveHold) && p.Now >= nextExclusiveProbe)
            {
                nextExclusiveProbe = p.Now.AddSeconds(2);
                bool? inUse = SystemAudio.DefaultDeviceInExclusiveUse();
                if (inUse == true && !exclusiveHold)
                {
                    exclusiveHold = true;
                    Log.Write("output device is in exclusive use by another app (" + Trim(p.St.CaptureError) + "); waiting for it to be released");
                    Notify("Another app is using the audio device in exclusive mode (e.g. TIDAL Exclusive Mode, foobar2000 WASAPI exclusive/ASIO). " +
                           "Haptics resume when it releases the device.", true);
                }
                else if (inUse == false && exclusiveHold)
                {
                    exclusiveHold = false;
                    Log.Write("output device released by the exclusive-mode app -> re-arm");
                    backoffIndex = 0; nextKickAllowed = DateTime.MinValue;
                    Kick("output device released by an exclusive-mode app", false);
                    return true;
                }
            }
            if (exclusiveHold) brokenSince = DateTime.MaxValue;   // no futile re-arms while the device is held
            return false;
        }

        // says once why an idle engine is left alone
        void LogIdleHold(Poll p)
        {
            if (!p.Idle) { loggedIdleHold = false; return; }
            if (p.Broken || !p.St.HidConnected || loggedIdleHold) return;
            loggedIdleHold = true;
            Log.Write(p.NativeGame != null ? "engine idle while " + p.NativeGame + " runs (native haptics: the game drives the controller itself) -> not interfering"
                    : p.WebAttached ? "engine idle while Space Station page is attached -> not interfering"
                    : "engine keeps going idle right after re-arm -> waiting for it to resume on its own");
        }

        // The engine's game list marks games that drive the controller themselves as native-only; while one
        // runs the engine stays Idle and a re-arm only bounces back. Looked up while idle, every few seconds.
        string NativeGameRunning(Poll p)
        {
            if (!p.Idle) { nativeGame = null; nextNativeCheck = DateTime.MinValue; return null; }
            if (p.Now < nextNativeCheck) return nativeGame;
            nextNativeCheck = p.Now.AddSeconds(NativeGameCheckSec);
            string found = NativeGame(LoadGames(false), RunningProcessNames());
            if (found != nativeGame && found != null) Log.Write("native haptics game running: " + found);
            nativeGame = found;
            return found;
        }

        // Is this profile a native haptics game's? Flydigi can move a game there at any time (Zenless Zone Zero
        // on 2026-12-02), so it is checked against the current game list whenever the guard would touch a profile.
        bool IsNativeScope(string scope)
        {
            return IsNative(LoadGames(false), scope);
        }

        internal static bool IsNative(List<XHapticsGame> games, string scope)
        {
            return games != null && scope != null && games.Any(g => g.Id == scope && g.NativeOnly);
        }

        internal static string NativeGame(List<XHapticsGame> games, HashSet<string> runningProcesses)
        {
            if (games == null) return null;
            return games.Where(g => g.NativeOnly)
                        .Select(g => new { Game = g, Process = g.ProcessNames.FirstOrDefault(runningProcesses.Contains) })
                        .Where(m => m.Process != null)
                        .Select(m => m.Game.Name ?? m.Process)
                        .FirstOrDefault();
        }

        // 1) as a re-arm reason: broken for brokenPersistSec, and not judged right after a re-arm (the engine
        // needs a few seconds to come back)
        internal string EngineStopped(Poll p)
        {
            if (!p.Broken || (p.Now - brokenSince).TotalSeconds < Settings.BrokenPersistSec || p.SinceKick < Settings.RearmGraceSec) return null;
            var st = p.St;
            return string.Format("engine stopped (session={0}, capture={1}, output={2}{3}{4})", st.SessionState, st.CaptureRunning, st.OutputRunning,
                                 st.CaptureError.Length > 0 ? ", capErr=" + st.CaptureError : "",
                                 st.OutputError.Length > 0 ? ", outErr=" + st.OutputError : "");
        }

        // 2) audio is playing but the engine's capture counter is frozen.
        // Per-game scopes capture only the game's process (process-loopback), so the system-wide meter says
        // nothing about what the engine should hear; rules 2 and 3 only compare levels for system capture.
        internal string CaptureFrozen(Poll p)
        {
            var st = p.St;
            if (st.FrameSeq != lastSeq) { lastSeq = st.FrameSeq; seqChangedAt = p.Now; audioSecondsWhileStalled = 0; }
            else if (p.Awake && st.SystemCapture && p.SystemPeak > Settings.AudioPeakThreshold) audioSecondsWhileStalled++;
            bool frozen = p.Awake && st.CaptureRunning && (p.Now - seqChangedAt).TotalSeconds >= Settings.StallSec &&
                          audioSecondsWhileStalled >= Settings.StallAudioSec;
            return frozen ? "audio is playing but the engine capture is frozen" : null;
        }

        // 3) loud system audio while the engine hears silence (bound to the wrong endpoint)
        internal string EngineDeaf(Poll p)
        {
            var st = p.St;
            bool engineSilent = st.EnginePeak < Settings.EngineSilentPeak;
            if (p.Awake && st.CaptureRunning && st.SystemCapture && p.SystemPeak > Settings.LoudPeakThreshold && engineSilent) silentMismatch++;
            else if ((!st.SystemCapture || !engineSilent) && silentMismatch > 0) silentMismatch--;
            return silentMismatch >= Settings.SilentMismatchKick ? "audio is playing but the engine only hears silence" : null;
        }

        // 4) per-game capture still bound to a game process that has exited
        internal string CaptureOrphaned(Poll p)
        {
            var st = p.St;
            if (st.HidConnected && st.CaptureRunning && !st.SystemCapture && st.CapturePid > 0 && !ProcessAlive((int)st.CapturePid))
            { if (deadPidSince == DateTime.MaxValue) deadPidSince = p.Now; }
            else deadPidSince = DateTime.MaxValue;
            return (p.Now - deadPidSince).TotalSeconds >= Settings.BrokenPersistSec
                ? "game exited but the engine is still bound to its process (PID " + st.CapturePid + ")" : null;
        }

        // Resets the re-arm back-off once everything has been fine for healthyResetSec.
        void TrackHealthy(Poll p, bool faulty)
        {
            if (faulty || !p.St.HidConnected) healthySince = p.Now;
            else if ((p.Now - healthySince).TotalSeconds >= Settings.HealthyResetSec) backoffIndex = 0;
        }
    }
}
