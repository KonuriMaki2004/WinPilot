using System.IO;
using System.Text.Json;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;

namespace WinPilot.Tests;

internal static class BackgroundPolicyTests
{
    public static void RunAll(Action<string, Action> run, Action<bool, string> assert)
    {
        run("BG20: an unresolved foreground cannot leave the HUD claiming the writer is ready", () =>
        {
            using var env = new BrokerScenario();
            var sid = env.Open(A);
            var lease = env.Send(sid, A, "acquire_background");
            var response = env.Broker.BackgroundCommand(sid, new BrokerRequest
            {
                Type = "release_background", SessionId = sid, BrokerInstanceId = env.Broker.InstanceId,
                BackgroundTarget = A, LeaseId = lease.LeaseId, BackgroundEpoch = lease.BackgroundEpoch,
                ModeLabel = "foreground_unknown"
            });
            assert(response.Ok && env.Broker.BuildStatusSnapshot().Sessions?.Single().BackgroundState == "needs_observation",
                "The agent must observe again before continuing.");
        });

        run("BG16: even an empty append must verify the exact original content", () =>
        {
            assert(TypeVerification.EvaluateValueReadback("before", "after", "", "append") ==
                   ValueReadbackVerdict.PartiallyChanged, "An unexpected edit is not a successful empty append.");
            assert(TypeVerification.EvaluateValueReadback("before", "before", "", "append") ==
                   ValueReadbackVerdict.Matched, "Empty append preserves the original value.");
            assert(TypeVerification.EvaluateValueReadback("before", "", "", "replace") ==
                   ValueReadbackVerdict.Matched, "An explicit clear remains valid.");
        });

        run("BG14: each locale names the bound-window policy and its distinct safety outcomes", () =>
        {
            foreach (var tag in WinPilotStrings.SupportedLanguages)
            {
                var ui = WinPilotStrings.ForLocale(tag);
                var labels = ui.Protection;
                string[] states = ["ready", "observing", "writing", "uia_invoke", "uia_value", "target_busy",
                    "target_in_use", "window_minimized", "target_dialog", "target_closed", "lease_expired", "denied",
                    "delivery_unknown", "needs_observation"];
                var reported = states.Select(s => labels.ForState(s)).ToHashSet();
                assert(!string.IsNullOrEmpty(labels.Banner) && !reported.Any(string.IsNullOrWhiteSpace) &&
                    reported.Count == states.Length && labels.ForState("unexpected") == labels.ForState("needs_observation"),
                    $"{tag}: protection states must be distinct, localized and fail safely.");
            }
        });

        run("BG11: stale observations on a shared resource expire even if a writer dies mid-command", () =>
        {
            foreach (string reason in new[] { "release", "crash", "expire", "eof" })
            {
                using var env = new BrokerScenario();
                var a = env.Open(A);
                var b = env.Open(B);
                var c = env.Open(C);
                var read = env.Send(c, C, "background_status");
                var other = env.Send(b, B, "background_status");
                var lease = env.Send(a, A, "acquire_background");
                assert(env.Send(a, A, "begin_background_write", lease).Ok, "A holds writer grant.");
                var during = env.Send(c, C, "background_status");
                assert(during.Ok, "Concurrent reads remain available.");
                if (reason == "crash") env.Broker.OnClientProcessExited(a);
                else if (reason == "eof") env.Broker.UnregisterSession(a);
                else
                {
                    assert(env.Send(a, A, "finish_background_write", lease).Ok, "Finish write.");
                    if (reason == "expire") env.Now += 3100;
                    else env.Send(a, A, "release_background", lease);
                }
                var next = env.Send(c, C, "acquire_background");
                assert(next.Ok && next.BackgroundRevision > Math.Max(read.BackgroundRevision, during.BackgroundRevision),
                    "Require a new observation after peer " + reason);
                assert(env.Send(b, B, "background_status").BackgroundRevision == other.BackgroundRevision,
                    "Do not invalidate unrelated applications.");
            }
        });

        run("BG12: background audit carries the current user epoch without treating unrelated input as takeover", () =>
        {
            var user = new UserActivity();
            using var broker = new WinPilotBroker(user, enableWatchdog: false, backgroundApplication: _ => "writer");
            string sid = broker.RegisterSession("test", null, 100, 1, false).SessionId!;
            BrokerResponse Send(string type) => broker.BackgroundCommand(sid, new BrokerRequest
            {
                Type = type, BackgroundTarget = A, SessionId = sid, BrokerInstanceId = broker.InstanceId
            });
            assert(Send("bind_background").Ok, "Bound.");
            user.UserInputEpoch = 37;
            var grant = Send("acquire_background");
            assert(grant.Ok && grant.UserInputEpoch == 37, "Report live input epoch.");
        });

        run("BG13: a pipe cannot silently swap its bound session on a second registration", () =>
        {
            using var broker = new WinPilotBroker(enableWatchdog: false);
            string pipe = "WinPilot.Tests." + Guid.NewGuid().ToString("N");
            using var server = new BrokerPipeServer(broker, pipeName: pipe);
            server.Start();
            using var client = new BrokerClient(pipe);
            assert(client.TryEnsureConnected(1500), "Client registration.");
            var original = client.SessionId!;
            broker.TriggerUserAgentPauseToggle(original);
            assert(client.Send(new BrokerRequest { Type = "register_session" })?.Ok == false &&
                broker.BuildStatusSnapshot().Sessions?.Single().SessionId == original,
                "Second registration must preserve the bound session and pause.");
        });

        run("BG09: an ordinary background writer must respect protected ownership without taking the desktop", () =>
        {
            using var env = new BrokerScenario();
            var bound = env.Open(A);
            var normal = env.Open(null);
            var first = env.Send(bound, A, "acquire_background");
            BrokerResponse Acquire() => env.Broker.BackgroundCommand(normal, new BrokerRequest
            {
                Type = "acquire_background", ModeLabel = "ordinary", SessionId = normal,
                BrokerInstanceId = env.Broker.InstanceId, BackgroundTarget = A
            });
            assert(first.Ok && Acquire().ErrorCode == "target_busy", "Normal background client must wait for protected writer.");
            env.Send(bound, A, "release_background", first);
            var ordinary = Acquire();
            assert(ordinary.Ok && !env.Send(bound, A, "acquire_background").Ok, "Protected client must also wait.");
            assert(env.Broker.BuildStatusSnapshot().ActiveLease == null, "No desktop takeover.");
        });

        run("BG10: ambiguous process and title selectors never prefer the foreground or a sibling", () =>
        {
            WindowInfoModel[] windows =
            [
                new() { Hwnd = 0x123, ProcessName = "Writer", Title = "Plan", IsForeground = true },
                new() { Hwnd = 0x124, ProcessName = "Writer", Title = "Plan" }
            ];
            assert(WindowManager.SelectUnique(windows, "Writer") == null &&
                WindowManager.SelectUnique(windows, "Plan") == null, "Reject ambiguous app and title.");
            assert(WindowManager.SelectUnique(windows, "0x124") == windows[1], "Exact HWND selects precisely.");
            windows[1].Title = "0x125 Notes";
            assert(WindowManager.SelectUnique(windows, "0x125") == null, "Missing HWND cannot become a title lookup.");
            assert(WindowManager.SelectUnique(windows, "Notes") == windows[1], "Unique substring still works.");
        });
        run("BG08: independent audit writers cannot lose records or reuse action IDs", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                Parallel.For(0, 4, n =>
                {
                    var log = new AuditLogger(path);
                    for (int i = 0; i < 50; i++)
                        log.Record(new AuditEvent
                        {
                            ActionId = AuditLogger.NextActionId(), Agent = $"writer{n}", Action = "type",
                            Delivery = "background_uia:ValuePattern", VerificationStatus = "verified"
                        });
                });
                var ids = File.ReadAllLines(path).Select(s => JsonSerializer.Deserialize<JsonElement>(s)
                    .GetProperty("actionId").GetString()).ToHashSet();
                assert(ids.Count == 200, $"Expected 200 distinct audit events, got {ids.Count}.");
            }
            finally { File.Delete(path); }
        });

        run("BG01: v2 protected binding requires verified window identity and exact pipe session", () =>
        {
            using var broker = new WinPilotBroker(enableWatchdog: false);
            string pipe = "WinPilot.Tests." + Guid.NewGuid().ToString("N");
            using var server = new BrokerPipeServer(broker, pipeName: pipe);
            server.Start();
            using var a = new BrokerClient(pipe);
            using var b = new BrokerClient(pipe);
            assert(a.TryEnsureConnected(1500) && b.TryEnsureConnected(1500), "Expected two active connections.");
            var missing = a.Send(new BrokerRequest { Type = "bind_background" });
            assert(missing?.ErrorCode == "window_identity_changed", "A missing window identity cannot bind: " + missing?.ErrorCode);
            var forged = a.Send(new BrokerRequest { Type = "acquire_background", SessionId = b.SessionId });
            assert(forged?.ErrorCode == "session_mismatch", "Use the registered session on this connection only.");
        });

        run("BG02: distinct apps overlap, shared apps and desktop writes serialize, bindings stay immutable", () =>
        {
            using var env = new BrokerScenario();
            var a = env.Open(A);
            var b = env.Open(B);
            var c = env.Open(C);
            var plain = env.Open(null);
            var first = env.Send(a, A, "acquire_background");
            var second = env.Send(b, B, "acquire_background");
            assert(first.Ok && second.Ok && first.BackgroundEpoch != second.BackgroundEpoch, "Independent application leases must overlap.");
            assert(env.Send(c, C, "acquire_background").ErrorCode == "target_busy", "Separate PIDs may still share one application.");
            assert(env.Send(c, A, "bind_background").ErrorCode == "target_conflict", "Cannot rebind.");
            assert(env.Send(a, B, "check_background", first).ErrorCode == "target_conflict", "Reject switched target.");
            assert(!env.Send(c, C, "release_background", first).Ok, "Cannot release another lease.");
            assert(!env.Broker.AcquireDesktopLease(plain, env.Broker.InstanceId, A.Hwnd, A.ProcessId, "writer").Ok, "Desktop must wait.");
            assert(env.Send(a, A, "release_background", first).Ok && env.Send(b, B, "release_background", second).Ok, "Release both.");
            assert(!env.Broker.AcquireDesktopLease(a, env.Broker.InstanceId, A.Hwnd, A.ProcessId, "writer").Ok, "A protected session cannot take the desktop.");
            var desktop = env.Broker.AcquireDesktopLease(plain, env.Broker.InstanceId, A.Hwnd, A.ProcessId, "writer");
            assert(desktop.Ok && env.Send(c, C, "acquire_background").ErrorCode == "target_busy", "Desktop and background must not overlap.");
            env.Broker.ReleaseDesktopLease(plain, desktop.LeaseId, env.Broker.InstanceId);
            assert(env.Send(c, C, "acquire_background").Ok, "Application may write after release.");
        });

        run("BG03: revocation, restart, PID reuse, TTL, EOF and process death never resurrect a write", () =>
        {
            foreach (string fault in new[] { "global", "agent", "model", "stop", "expire", "disconnect", "crash", "restart", "reuse" })
            {
                using var env = new BrokerScenario();
                var a = env.Open(A);
                var b = env.Open(A);
                var lease = env.Send(a, A, "acquire_background");
                assert(lease.Ok && env.Send(a, A, "check_background", lease).Ok, "Initial grant " + fault);
                switch (fault)
                {
                    case "global": env.Broker.TriggerUserPauseToggle(); env.Broker.TriggerUserPauseToggle(); break;
                    case "agent": env.Broker.TriggerUserAgentPauseToggle(a); env.Broker.TriggerUserAgentPauseToggle(a); break;
                    case "model": env.Broker.TryModelPause(a); env.Broker.TryModelResume(a); break;
                    case "stop": env.Broker.TriggerUserEmergencyStop(); env.Broker.TriggerUserPauseToggle(); break;
                    case "expire": env.Now += 3100; break;
                    case "disconnect": env.Broker.UnregisterSession(a); break;
                    case "crash": env.Broker.OnClientProcessExited(a); break;
                    case "restart": lease.BrokerInstanceId = "previous"; break;
                    case "reuse": env.Reused = true; break;
                }
                assert(!env.Send(a, A, "begin_background_write", lease).Ok, "Invalidated token " + fault);
                if (fault is not ("restart" or "reuse")) assert(env.Send(b, A, "acquire_background").Ok, "Reclaim orphan " + fault);
            }
        });

        run("BG04: in-flight writes remain exclusive across expiry until drained and are never re-authorized", () =>
        {
            using var env = new BrokerScenario();
            var a = env.Open(A);
            var b = env.Open(A);
            env.Broker.TriggerUserBackgroundLockToggle();
            var lease = env.Send(a, A, "acquire_background");
            assert(lease.Ok && env.Send(a, A, "begin_background_write", lease).Ok, "Semantic delivery allowed under background-only.");
            assert(!env.Send(a, A, "begin_background_write", lease).Ok, "No reentrant mutation.");
            env.Now += 3001;
            assert(!env.Send(a, A, "check_background", lease).Ok && !env.Send(b, A, "acquire_background").Ok,
                "No parallel delivery while a call issued before expiry is still in flight.");
            assert(env.Send(a, A, "release_background", lease).Ok && env.Send(b, A, "acquire_background").Ok, "Drain after timeout.");
        });
    }

    private static readonly WindowIdentity A = new("0x00001001", 101, 123, 1, 11, "edit");
    private static readonly WindowIdentity B = new("0x00001002", 102, 124, 1, 12, "form");
    private static readonly WindowIdentity C = new("0x00001003", 103, 125, 1, 13, "edit");

    private sealed class UserActivity : IInputOwnershipSource
    {
        public IntPtr InputTag => 1;
        public long UserInputEpoch { get; set; }
        public bool IsHealthy => true;
        public bool HasUserIntervenedSince(long baselineEpoch) => baselineEpoch != UserInputEpoch;
    }

    private sealed class BrokerScenario : IDisposable
    {
        public long Now;
        public bool Reused;
        public WinPilotBroker Broker { get; }
        public BrokerScenario() => Broker = new WinPilotBroker(enableWatchdog: false, monotonicMsProvider: () => Now,
            backgroundApplication: id => Reused ? null : id == B ? "form" : "writer");
        public string Open(WindowIdentity? target)
        {
            string sid = Broker.RegisterSession("test", null, 10, 1, false).SessionId!;
            if (target != null && !Send(sid, target, "bind_background").Ok) throw new Exception("Cannot bind test window.");
            return sid;
        }
        public BrokerResponse Send(string sid, WindowIdentity target, string method, BrokerResponse? grant = null)
            => Broker.BackgroundCommand(sid, new BrokerRequest
            {
                Type = method, BackgroundTarget = target, SessionId = sid,
                BrokerInstanceId = grant?.BrokerInstanceId ?? Broker.InstanceId,
                LeaseId = grant?.LeaseId, BackgroundEpoch = grant?.BackgroundEpoch
            });
        public void Dispose() => Broker.Dispose();
    }
}
