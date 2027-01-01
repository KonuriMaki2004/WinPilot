using System.Diagnostics;
using WinPilot.Core.Broker;
using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

public sealed partial class PilotSession
{
    // A deliberately small allow-list. These routes never enter the raw input
    // router, the clipboard, the desktop lease code or a focus-restore finally.
    private static bool Allowed(BatchStep step)
    {
        if (step.X.HasValue || step.Y.HasValue || step.ToX.HasValue || step.ToY.HasValue ||
            step.Keys != null || step.ToRefId != null || step.PressEnter || step.AllowSubmit ||
            step.AllowSystemShortcut || step.Button is not (null or "left")) return false;
        if (step.DelayAfterMs < 0 || step.Verify is not (null or "l1" or "auto")) return false;
        if (step.Action == "wait") return step.RefId == null && step.Expect == null && step.Text == null &&
            step.TextMode == null && !step.ClearFirst && step.Button == null && step.TimeoutMs > 0;
        if (string.IsNullOrWhiteSpace(step.RefId)) return false;
        if (step.Expect is { } condition)
        {
            if (condition.TimeoutMs <= 0 || (condition.EqualsValue != null && condition.Text != null)) return false;
            bool valid = condition.Kind switch
            {
                "value_equals" => step.Action == "type" && (condition.EqualsValue ?? condition.Text) != null,
                "value_contains" => step.Action == "type" && !string.IsNullOrEmpty(condition.Text ?? condition.EqualsValue),
                "text_appears" or "window_title_contains" => !string.IsNullOrWhiteSpace(condition.Text),
                _ => false
            };
            if (!valid) return false;
        }
        return step.Action switch
        {
            "click" => step.Text == null && step.TextMode == null && !step.ClearFirst,
            "type" => (step.ClearFirst ? step.TextMode is null or "replace" : step.TextMode is "replace" or "append") &&
                      step.NewlinePolicy is null or "preserve" && step.Text != null && !step.Text.Contains('\0'),
            _ => false
        };
    }

    private ActionResult ProtectedWrite(BatchStep step, string? window, string? mode, string? snapshotId)
    {
        step.DelayAfterMs = 0;
        var batch = ProtectedBatchAsync([step], window, mode, snapshotId, false, null, null)
            .GetAwaiter().GetResult();
        return batch.StepResults[0];
    }

    private async Task<BatchResult> ProtectedBatchAsync(IReadOnlyList<BatchStep> steps, string? window, string? mode,
        string? snapshotId, bool snapshotAfter, SnapshotOptions? finalOptions, FocusPolicy? focusPolicy)
    {
        var timer = Stopwatch.StartNew();
        var batch = new BatchResult
        {
            BoundWindowHwndHex = ProtectedWindow, TotalSteps = steps.Count, Retryable = false,
            FocusRestored = false, CursorRestored = false, MayHaveApplied = false, ForegroundImpact = "not_attempted"
        };
        BatchResult Stop(ActionResult failure)
        {
            batch.Success = false;
            batch.StepResults.Add(failure);
            batch.ErrorCode = failure.ErrorCode;
            batch.Message = batch.CompletedSteps == 0 ? failure.Message :
                $"{batch.CompletedSteps} step(s) completed before the stop. Do not replay the batch. {failure.Message}";
            batch.ElapsedMs = timer.ElapsedMilliseconds;
            return batch;
        }

        string action = steps.Count == 1 && steps[0]?.Action is "type" or "click" ? steps[0].Action : "batch";
        if (mode is not (null or "background") || focusPolicy != null || steps.Count == 0 ||
            steps.Any(step => step == null || !Allowed(step)) ||
            (snapshotAfter && finalOptions != null && (!BoundSelector(finalOptions.Window) ||
                finalOptions.FullScreen || finalOptions.MonitorIndex != null ||
                finalOptions.SaveToPath != null || finalOptions.CaptureMethod?.ToLowerInvariant() is not ("wgc" or "auto" or "printwindow"))))
            return Stop(ProtectedDenied(action));
        if (Observe(window, out var stamp) is { } error)
            return Stop(ProtectedDenied(action, error));
        if (string.IsNullOrWhiteSpace(snapshotId) || !_snapshotRing.TryGetValue(snapshotId, out var ctx) ||
            Environment.TickCount64 - ctx.CapturedAtMs is < 0 or > ReferenceLifetimeMs)
            return Stop(ProtectedDenied(action, "snapshot_expired"));
        if (ctx.Identity != _protection!.Target || ctx.ProtectedObservation != stamp || ctx.Binding == null)
            return Stop(ProtectedDenied(action, "needs_observation"));

        bool requiresObservation = false;
        foreach (var step in steps.Where(s => s.Action != "wait"))
        {
            // A dispatch-only Invoke must be the last mutation. A following
            // read-only wait or final snapshot is still useful and safe.
            if (requiresObservation) return Stop(ProtectedDenied(action, "needs_observation"));
            requiresObservation = step.Action == "click" && step.Expect == null;
            if (!ctx.ElementsByRef.TryGetValue(step.RefId!, out var info) || info.Source != "uia" ||
                info.ControlType != (step.Action == "type" ? "Edit" : "Button"))
                return Stop(ProtectedDenied(action, "pattern_not_allowed"));
            if (!TryResolveLiveUia(ctx, info, out var live) || live == null)
                return Stop(ProtectedDenied(action, "stale_element"));
            if (BackgroundUia.ProviderError(live, step.Action, protect: true) is string reason)
                return Stop(ProtectedDenied(action, reason));
        }

        var lease = BackgroundRpc("acquire_background");
        if (!lease.Ok || string.IsNullOrEmpty(lease.LeaseId) || lease.BackgroundEpoch is not > 0)
            return Stop(ProtectedDenied(action, lease.ErrorCode ?? "broker_unavailable"));

        batch.LeaseEpoch = lease.BackgroundEpoch.Value;
        string status = "ready";
        try
        {
            if (lease.BackgroundRevision != stamp.Revision)
                return Stop(ProtectedDenied(action, status = "needs_observation"));
            foreach (var step in steps)
            {
                ActionResult result;
                if (CheckWriter(lease, stamp, out _) is string invalid)
                    result = ProtectedDenied(step.Action, invalid);
                else if (step.Action == "wait")
                    result = await WaitInternalAsync(step.WaitForText, step.TimeoutMs, ProtectedWindow, snapshotId,
                        ctx.Binding, _protection.BrokerId).ConfigureAwait(false);
                else
                    result = DeliverProtected(step, ctx, stamp, lease);

                if (result.MayHaveApplied == true) batch.MayHaveApplied = true;
                if (result.ForegroundImpact is string effect and not "not_attempted" &&
                    (effect != "unchanged" || batch.ForegroundImpact == "not_attempted"))
                    batch.ForegroundImpact = effect;
                if (result.ErrorCode is "target_in_use" or "target_dialog" or "foreground_changed" or "foreground_unknown")
                    batch.ForegroundImpact = result.ErrorCode;
                if (!result.Success)
                {
                    status = result.ErrorCode ?? "denied";
                    Interlocked.Increment(ref _observationEpoch);
                    return Stop(result);
                }
                batch.StepResults.Add(result);
                batch.CompletedSteps++;
                if (step.Action == "click") status = step.Expect == null ? "delivery_unknown" : "uia_invoke";
                if (step.Action == "type") status = "uia_value";
                int delay = step.DelayAfterMs - (int)(result.Verification?.ElapsedMs ?? 0);
                if (delay > 0 || step.Action == "wait")
                {
                    if (delay > 0) await Task.Delay(Math.Min(delay, 5000)).ConfigureAwait(false);
                    if (CheckWriter(lease, stamp, out _) is string lost)
                    {
                        status = lost;
                        Interlocked.Increment(ref _observationEpoch);
                        batch.ErrorCode = lost;
                        if (lost is "target_in_use" or "target_dialog" or "foreground_changed" or "foreground_unknown")
                            batch.ForegroundImpact = lost;
                        batch.Message = "Authority changed after delivery. Observe the target before continuing.";
                        batch.ElapsedMs = timer.ElapsedMilliseconds;
                        return batch;
                    }
                }
            }
        }
        finally
        {
            BackgroundRpc("release_background", lease, state: status);
        }

        if (requiresObservation) Interlocked.Increment(ref _observationEpoch);
        batch.Success = true;
        if (snapshotAfter)
        {
            var options = finalOptions ?? new SnapshotOptions();
            options.Freshness = "after_action";
            options.AfterQpcTicks = Stopwatch.GetTimestamp();
            options.AfterFrameSequence = ctx.Snapshot.FrameSequence;
            batch.FinalSnapshot = await SnapshotInternalAsync(options, null).ConfigureAwait(false);
            if (!batch.FinalSnapshot.Success)
            {
                batch.Success = false;
                batch.ErrorCode = batch.FinalSnapshot.ErrorCode;
                batch.Message = "Steps delivered. Final observation failed. Do not replay the batch.";
            }
        }
        batch.ElapsedMs = timer.ElapsedMilliseconds;
        return batch;
    }

    private string? CheckWriter(BrokerResponse lease, Observation expected, out WindowActivity sample,
        string? begin = null, Func<bool>? stillCurrent = null)
    {
        string? Validate(WindowActivity state) => state.Block ??
            (state.Visits != expected.Visits || Interlocked.Read(ref _observationEpoch) != expected.LocalEpoch
                ? "needs_observation" : null);

        string? Authorize(string? action, bool waited)
        {
            if (waited && stillCurrent != null && !stillCurrent()) return "needs_observation";
            var grant = BackgroundRpc(action == null ? "check_background" : "begin_background_write", lease, action: action);
            if (!grant.Ok) return grant.ErrorCode ?? "broker_unavailable";
            return grant.BackgroundRevision != expected.Revision ? "needs_observation" : null;
        }

        sample = default;
        if (CheckBoundAuthority() is string blocked) return blocked;
        sample = ReadActivity(out bool waited);
        if (Validate(sample) is string stale) return stale;
        if (Authorize(begin, waited) is string denied) return denied;

        // A gap after the grant spends the same one recovery opportunity.
        // Recheck the existing lease, never begin a second write. The last
        // sample must be fresh with no intervening RPC or UIA lookup.
        if (!waited)
        {
            sample = ReadActivity(out bool gap);
            string? issue = Validate(sample);
            if (!gap || issue != null) return issue;
            if (Authorize(null, true) is string lost) return lost;
        }
        sample = _protection!.Observer.Read();
        return Validate(sample);
    }

    private ActionResult DeliverProtected(BatchStep step, SnapshotCacheEntry ctx, Observation stamp, BrokerResponse lease)
    {
        var timer = Stopwatch.StartNew();
        var bound = _protection!;
        var target = bound.Target;
        var info = ctx.ElementsByRef[step.RefId!];
        if (!TryResolveLiveUia(ctx, info, out var live) || live == null)
            return ProtectedDenied(step.Action, "stale_element");

        WindowActivity before = default;
        bool began = false;
        string? Begin(Func<bool>? stillCurrent)
        {
            bool Revalidate() =>
                Environment.TickCount64 - ctx.CapturedAtMs is >= 0 and <= ReferenceLifetimeMs &&
                TryResolveLiveUia(ctx, info, out var current) && current != null &&
                BackgroundUia.ProviderError(current, step.Action, protect: true) == null &&
                stillCurrent?.Invoke() == true;
            string? reason = CheckWriter(lease, stamp, out before, step.Action, Revalidate);
            began = reason == null;
            return reason;
        }

        string textMode = step.ClearFirst ? "replace" : step.TextMode ?? "replace";
        ActionResult? result;
        try
        {
            result = step.Action == "click"
                ? BackgroundUia.Activate(target.Hwnd, live, Begin, buttonOnly: true)
                : BackgroundUia.SetValue(target.Hwnd, live, step.Text!, textMode, Begin, editOnly: true);
            if (result == null) return ProtectedDenied(step.Action, "pattern_not_allowed");
            if (result.Success && step.Expect != null)
                ApplyVerification(result, ctx.Binding, live, null, "l1", step.Expect, step.Text, textMode, lease);
        }
        catch
        {
            if (!began) return ProtectedDenied(step.Action, "uia_client_unavailable");
            result = Fail(step.Action, "uia_delivery_unknown", "Inspect the target before continuing.");
            result.Delivery = step.Action == "click" ? "background_uia:InvokePattern" : "background_uia:ValuePattern";
        }

        result.BackgroundEpoch = lease.BackgroundEpoch;
        result.Retryable = false;
        result.MayHaveApplied = began;
        result.FocusRestored = false;
        result.CursorRestored = false;
        result.ForegroundImpact = "not_attempted";
        if (began)
        {
            // Invoke can post the application callback. Allow its activation and
            // modal events to reach the monitor before authorizing the next step.
            if (step.Action == "click") Thread.Sleep(40);
            var after = ReadActivity(out _);
            var finish = BackgroundRpc("finish_background_write", lease);
            string? issue = after.Block;
            if (after.Visits != before.Visits) issue ??= after.LastInterruption ?? "foreground_changed";
            result.ForegroundImpact = issue is "target_dialog" or "foreground_changed" or "target_in_use" or "foreground_unknown" ? issue :
                (before.Foreground != after.Foreground || before.Focus != after.Focus ||
                before.ClipboardSequence != after.ClipboardSequence ? "other_activity" : "unchanged");
            result.Verification ??= new VerificationResult
            {
                Status = "unknown", Method = "dispatch_only", Detail = "Delivery alone does not verify the application's effect."
            };
            if (result.Success && result.Verification.Method == "dispatch_only")
                result.Message = "Invoke dispatched. Verify the effect with a fresh observation before another write.";
            if (!finish.Ok) issue ??= finish.ErrorCode ?? "broker_unavailable";
            if (issue != null)
            {
                result.Success = false;
                result.ErrorCode = issue;
                result.Message = "The operation may have taken effect. Stopped without replay or focus restoration. Observe again.";
            }
        }
        result.ElapsedMs = timer.ElapsedMilliseconds;
        RecordActionAudit(result, ctx.Binding);
        return result;
    }
}
