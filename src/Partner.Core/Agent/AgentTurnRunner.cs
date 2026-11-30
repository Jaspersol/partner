using System.Globalization;
using Partner.Core.Agent.Delegation;
using Partner.Core.Agent.Hooks;
using Partner.Core.Agent.Llm;
using Partner.Core.Agent.Tools;
using Partner.Core.Contracts;
using Partner.Core.Memory;
using Partner.Core.Queue;
using Partner.Core.Sessions;

namespace Partner.Core.Agent;

public sealed record AgentTurnOptions
{
    /// <summary>Hard cap on steps inside one turn (a budget, not a semantic limit).
    /// <para>The floor every family budget stands on; see <see cref="ToolStepBudgets"/>.</para></summary>
    public int MaxSteps { get; init; } = 8;

    /// <summary>
    /// Step budgets beyond <see cref="MaxSteps"/>, by tool-name prefix. Keys are prefixes applied to tool names:
    /// <c>desktop</c> covers every <c>desktop_*</c> tool, <c>mcp_</c> covers the server-bridged ones. A larger
    /// ceiling only binds turns that were never going to finish.
    /// </summary>
    public IReadOnlyDictionary<string, int> ToolStepBudgets { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal) { ["desktop"] = 32, ["mcp_"] = 32, ["file_"] = 24, ["web_"] = 24 };

    /// <summary>
    /// The budget this turn runs under: the largest family budget among the tools <b>registered</b>, or
    /// <see cref="MaxSteps"/> when none of the keys matches. Keyed on the registry, not on what the model has
    /// called so far: the budget must apply from the first step.
    /// </summary>
    public int StepsAllowedFor(IEnumerable<string> registeredToolNames)
    {
        ArgumentNullException.ThrowIfNull(registeredToolNames);

        var budget = MaxSteps;
        foreach (var name in registeredToolNames)
        {
            foreach (var (prefix, steps) in ToolStepBudgets)
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal) && steps > budget)
                {
                    budget = steps;
                }
            }
        }

        return budget;
    }

    public int MaxTokens { get; init; } = 4096;

    /// <summary>Upper bound on concurrently dispatched tool calls.</summary>
    public int MaxParallelToolCalls { get; init; } = 4;

    public TimeSpan ToolTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one approval question stays open before it is denied. Mirrors
    /// <see cref="Tools.QueuedApprovalHandler"/>'s own default so a caller that overrides one does not
    /// silently get the other's answer.
    /// </summary>
    public TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The ceiling on one step's whole tool dispatch — every call, in parallel, including the wait for a human.
    /// <para>
    /// Not redundant with <see cref="ToolTimeout"/>: results are gathered with <c>Task.WhenAll</c>, which returns
    /// when the <i>slowest</i> call returns, and a per-call budget only binds a call that honours its own token.
    /// One tool that awaits something unbounded withholds every result, and with it the step and the turn.
    /// </para>
    /// </summary>
    public TimeSpan ToolDispatchTimeout { get; init; } = TimeSpan.FromSeconds(180);

    /// <summary>
    /// The model's context window in tokens; the prompt budget is this minus <see cref="MaxTokens"/>.</summary>
    public int ContextWindowTokens { get; init; } = 32768;

    /// <summary>
    /// A ceiling on one turn, enforced by the consumer loop rather than from in here. The queue is
    /// single-reader, so a turn that never returns parks every message behind it. Exposed for
    /// <see cref="Hosting.TurnLoop"/> to apply.
    /// </summary>
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public string? BaseSystemPrompt { get; init; }

    /// <summary>
    /// The system prompt, read at the start of every turn. When set it wins over <see cref="BaseSystemPrompt"/>,
    /// so an edit reaches the next turn without restarting the consumer.
    /// </summary>
    public Func<string?>? PromptSource { get; init; }

    /// <summary>
    /// Which session this runner's turns belong to, as hooks see it. The main agent is <c>main</c>; a sub-agent
    /// job names its own so a hook can tell the two apart.
    /// </summary>
    public string SessionId { get; init; } = "main";
}

public sealed record TurnResult(
    string Reason,
    int Steps,
    int AssistantMessages,
    int ToolCalls,
    long TurnStartSeq,
    long TurnEndSeq);

/// <summary>
/// Runs one turn for one already-claimed <see cref="InputItem"/>.
/// <para>
/// Invariants enforced here:
/// <list type="bullet">
///   <item>Event order is exactly <c>turn/start → step/start → user → system → assistant → tool/call → tool/result → step/end → turn/end</c>.</item>
///   <item>Every turn ends with a <c>turn/end</c> carrying a reason — including cancellation and error paths.</item>
///   <item>Tool results commit in <b>model order</b>, never completion order.</item>
///   <item>Tool failures and timeouts are fed back to the model as results; they do not abort the turn.</item>
///   <item>Hooks run in phase order; <c>Finally</c> always runs.</item>
/// </list>
/// </para>
/// </summary>
public sealed class AgentTurnRunner
{
    private readonly ISessionStore _session;
    private readonly ILlmClient _llm;
    private readonly IToolRegistry _tools;
    private readonly IToolGovernance _governance;
    private readonly IApprovalHandler _approval;
    private readonly IHookRegistry _hooks;
    private readonly IContextAssembler _assembler;
    private readonly AgentTurnOptions _options;
    private readonly IAssistantStream? _stream;
    private readonly IToolFailureLog? _failures;
    private readonly TimeProvider _clock;
    private readonly ITokenCounter _tokens;

    public AgentTurnRunner(
        ISessionStore session,
        ILlmClient llm,
        IToolRegistry tools,
        IToolGovernance governance,
        IApprovalHandler approval,
        IHookRegistry hooks,
        IContextAssembler? assembler = null,
        AgentTurnOptions? options = null,
        IAssistantStream? stream = null,
        IToolFailureLog? failures = null,
        TimeProvider? clock = null,
        ITokenCounter? tokens = null)
    {
        _tokens = tokens ?? new ApproximateTokenCounter();
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _governance = governance ?? throw new ArgumentNullException(nameof(governance));
        _approval = approval ?? throw new ArgumentNullException(nameof(approval));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
        _options = options ?? new AgentTurnOptions();
        _stream = stream;
        _assembler = assembler ?? new SessionWindowContextAssembler(
            session,
            _options.ContextWindowTokens,
            _options.MaxTokens,
            tokens: _tokens,
            baseSystemPrompt: _options.BaseSystemPrompt,
            promptSource: _options.PromptSource,
            reservedTokens: () => ToolResultBudget.SchemaTokens(_tools.Specs, _tokens));

        // Optional: a caller that wants the summary supplies a log, and one that does not pays nothing for it.
        _failures = failures;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// The consumer loop's ceiling on one turn, applied there because a turn cannot be trusted to return.
    /// </summary>
    public TimeSpan TurnTimeout => _options.TurnTimeout;

    public async Task<TurnResult> RunAsync(InputItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        // The queue owns claiming: a turn may only run an item the queue handed out.
        if (item.Status != InputItemStatus.Running)
        {
            throw new InvalidOperationException(
                $"Turn requires a claimed (Running) item; got '{item.Status}'. Take it from the input queue first.");
        }

        _hooks.ResetTurn();

        // Whether this turn's own message is already in the log, read from the log rather than from a local flag.
        // The input queue re-runs an interrupted Running item on restart, and nothing records which tool calls
        // already happened. A local flag would append a second User event with the same itemId but a new seq,
        // which shows the message twice and breaks memory's at-least-once guard (keyed on the event seq).
        var projected = await _session.ProjectAsync(ct).ConfigureAwait(false);
        var messageAlreadyLogged = false;
        foreach (var logged in projected.Items)
        {
            if (logged.Kind == SessionEventKind.User
                && logged.Meta is not null
                && logged.Meta.TryGetValue("itemId", out var loggedItemId)
                && string.Equals(loggedItemId, item.ItemId, StringComparison.Ordinal))
            {
                messageAlreadyLogged = true;
                break;
            }
        }

        var ctx = new HookContext
        {
            SessionId = _options.SessionId,
            Source = item.Source,
            InputPayload = item.Payload,
            WorkspaceDirectory = Environment.CurrentDirectory,
        };

        var turnStartSeq = await _session.AppendAsync(Event(SessionEventKind.TurnStart, item.Source, "turn", item), ct)
            .ConfigureAwait(false);

        var steps = 0;
        var assistantMessages = 0;
        var toolCalls = 0;
        var reason = TurnEndReason.Error;
        var turnEnded = false;

        try
        {
            // Phases 1..5 run once per turn, in order. PostDispatch is unconditional because this build has
            // no slash-command dispatch yet; a hook may ShortCircuit to skip the agent entirely.
            await RunPhaseAsync(AgentPhase.PreDispatch, ctx, ct).ConfigureAwait(false);
            await RunPhaseAsync(AgentPhase.PostDispatch, ctx, ct).ConfigureAwait(false);
            await RunPhaseAsync(AgentPhase.PreAgentBuild, ctx, ct).ConfigureAwait(false);
            await RunPhaseAsync(AgentPhase.PostAgentBuild, ctx, ct).ConfigureAwait(false);
            var preExecute = await RunPhaseAsync(AgentPhase.PreExecute, ctx, ct).ConfigureAwait(false);

            // ShortCircuit ends the turn now; SkipAgent (sticky) skips the agent steps entirely.
            if (preExecute == HookOutcome.ShortCircuit || _hooks.SkipAgent)
            {
                reason = TurnEndReason.Completed;
                ctx.Extras["turn.detail"] = preExecute == HookOutcome.ShortCircuit ? "short-circuit" : "skip-agent";
            }
            else
            {
                var initial = await _assembler
                    .AssemblePlannedAsync(item, ctx.InjectedPrompts, ctx.InjectedLabels, ct)
                    .ConfigureAwait(false);
                if (initial.Recall is { } recall)
                {
                    ctx.Inject(recall, priority: 50, label: SessionWindowContextAssembler.VolatileLabel);
                }
                var conversation = initial.Messages.ToList();

                // Where the newest step begins. Older tool results may be folded; this step's never are.
                var protectFrom = conversation.Count;

                // Empty means the message did not choose one, which leaves the configured default in place.
                var gear = string.IsNullOrWhiteSpace(item.ReasoningEffort) ? null : item.ReasoningEffort;

                // Seeded from the log, not from zero: a retried turn reuses the message it already logged instead
                // of appending a second copy.
                var userLoggedHere = messageAlreadyLogged;
                var systemLogged = false;
                var fileRetryBlocked = false;
                var reportAccepted = false;

                // The budget the toolset earns: a desktop turn gets room to look-act-look dozens of times,
                // a plain chat turn never notices the difference (it ends when the answer is written).
                var budget = _options.StepsAllowedFor(_tools.Specs.Select(spec => spec.Name));

                while (steps < budget)
                {
                    ct.ThrowIfCancellationRequested();
                    var schemaTokens = ToolResultBudget.SchemaTokens(_tools.Specs, _tokens);
                    var promptBudget = Math.Max(1,
                        ContextBudget.PromptBudget(_options.ContextWindowTokens, _options.MaxTokens)
                        - schemaTokens);
                    var resultCap = ToolResultBudget.ResultCap(promptBudget);

                    steps++;
                    await _session.AppendAsync(Event(SessionEventKind.StepStart, item.Source, $"step {steps}", item), ct)
                        .ConfigureAwait(false);

                    if (!userLoggedHere)
                    {
                        await _session.AppendAsync(Event(SessionEventKind.User, item.Source, item.Payload, item), ct)
                            .ConfigureAwait(false);
                        userLoggedHere = true;
                    }

                    if (!systemLogged && ctx.InjectedPrompts.Count > 0)
                    {
                        // One event per injected block, not one joined line. The label lets the session page show
                        // a block as the thing it is — a recall, a skill list — instead of an anonymous system
                        // line; a joined body could carry the label only as text the model would then also read.
                        var labels = ctx.InjectedLabels;
                        for (var at = 0; at < ctx.InjectedPrompts.Count; at++)
                        {
                            var label = at < labels.Count ? labels[at] : null;
                            await _session.AppendAsync(
                                Event(
                                    SessionEventKind.System,
                                    item.Source,
                                    ctx.InjectedPrompts[at],
                                    item,
                                    label is null ? null : new Dictionary<string, string> { ["label"] = label }),
                                ct).ConfigureAwait(false);
                        }

                        systemLogged = true;
                    }

                    // Every step of this turn uses the gear the message carried, so a tool loop cannot
                    // silently drop back to the global default halfway through.
                    ToolResultBudget.CollapseOlder(conversation, protectFrom, promptBudget, _tokens);

                    ToolMetrics.RecordSchemaTokens(schemaTokens);

                    var request = new LlmRequest(
                        conversation,
                        _tools.Specs,
                        _options.MaxTokens,
                        ReasoningEffort: gear);
                    var streamed = _stream is null
                        ? null
                        : new Action<string>(delta => _stream.OnAssistantDelta(item.ItemId, delta));
                    var reasoningDelta = _stream is null
                        ? null
                        : new Action<string>(delta => _stream.OnReasoningDelta(item.ItemId, delta));

                    var response = streamed is null
                        ? await _llm.CompleteAsync(request, ct).ConfigureAwait(false)
                        : await _llm.StreamWithReasoningAsync(request, streamed, reasoningDelta!, ct).ConfigureAwait(false);

                    // The server's own count is the only ground truth for the estimate; fed back so the next
                    // budget is closer. Taken before the answer is appended, because it describes what was sent.
                    if (response.PromptTokens > 0 && _tokens is ICalibratedTokenCounter calibrated)
                    {
                        calibrated.Calibrate(
                            ToolResultBudget.Measure(request.Messages, _tokens) + ToolResultBudget.SchemaTokens(_tools.Specs, _tokens),
                            response.PromptTokens);
                    }

                    // Reasoning is recorded, not just shown live: a thinking row that existed only while the
                    // model was writing would vanish the moment it answered.
                    if (!string.IsNullOrWhiteSpace(response.Reasoning))
                    {
                        await _session.AppendAsync(
                            Event(SessionEventKind.Thinking, item.Source, response.Reasoning!, item), ct)
                            .ConfigureAwait(false);
                    }

                    _stream?.OnReasoningCompleted(item.ItemId);

                    protectFrom = conversation.Count;

                    if (!string.IsNullOrEmpty(response.Text))
                    {
                        assistantMessages++;
                        await _session.AppendAsync(
                            Event(SessionEventKind.Assistant, item.Source, response.Text!, item), ct)
                            .ConfigureAwait(false);
                        conversation.Add(new LlmMessage("assistant", response.Text, response.ToolCalls));
                        _stream?.OnAssistantCompleted(item.ItemId);
                    }
                    else if (response.ToolCalls.Count > 0)
                    {
                        conversation.Add(new LlmMessage("assistant", null, response.ToolCalls));
                    }

                    if (response.ToolCalls.Count > 0)
                    {
                        toolCalls += response.ToolCalls.Count;

                        foreach (var call in response.ToolCalls)
                        {
                            await _session.AppendAsync(
                                Event(SessionEventKind.ToolCall, item.Source, call.Name, item, new Dictionary<string, string>
                                {
                                    ["id"] = call.Id,
                                    ["name"] = call.Name,
                                    // These names may be hallucinated even while no write tool is registered.
                                    // Never persist unvalidated mutation arguments, including malformed JSON.
                                    ["args"] = call.Name is "file_write" or "file_edit" ? "{}" : call.ArgumentsJson,
                                }), ct).ConfigureAwait(false);
                        }

                        var results = await ExecuteToolsAsync(response.ToolCalls, ct, fileRetryBlocked, resultCap).ConfigureAwait(false);

                        var scheduleParts = item.Source == InputSource.Schedule ? item.IdempotencyKey.Split(':', 3) : Array.Empty<string>();
                        var scheduled = scheduleParts.Length == 3 && scheduleParts[0] == "schedule" && scheduleParts[1].Length > 0;
                        var evidence = response.ToolCalls.Select((call, i) =>
                            scheduled && call.Name == "web_fetch"
                            && !(results[i].RequiresIntactContent && _tokens.Count(results[i].Content) > resultCap)
                            && results[i].CheckEvidence is { } check
                            && check.Target is { Length: 64 } && check.Target.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                            && (check.Status is >= 200 and <= 299 or >= 500 and <= 599)
                                ? check : null).ToArray();
                        var mixedTargets = evidence.Where(e => e is not null).GroupBy(e => e!.Target)
                            .Where(g => g.Any(e => e!.Status >= 500) && g.Any(e => e!.Status < 300))
                            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

                        for (var i = 0; i < response.ToolCalls.Count; i++)
                        {
                            var call = response.ToolCalls[i];
                            // Capped before it is logged as well as before it is sent: the next turn replays this
                            // log, and one oversized entry would make the assembler drop everything older.
                            var intactDropped = results[i].RequiresIntactContent && _tokens.Count(results[i].Content) > resultCap;
                            var cappedContent = results[i].RequiresIntactContent
                                ? results[i].Content : ToolResultBudget.Clamp(results[i].Content, resultCap, _tokens);
                            var pageDropped = call.Name == "file_read" && results[i].Ok
                                && cappedContent != results[i].Content;
                            var result = intactDropped
                                ? new ToolResult(false, "result_too_large: 额度不足，本页未返回，游标未推进。")
                                : pageDropped
                                    ? new ToolResult(false, "result_too_large: 文件读取结果超过上下文预算，本页内容未返回。请用相同 path 和 offset、较小的 limit 重新读取；不要跳到下一页。")
                                    : results[i] with { Content = cappedContent };
                            ToolMetrics.RecordOutcome(call.Name, result);
                            if (ToolMetrics.ResultTokensEnabled)
                            {
                                ToolMetrics.RecordResultTokens(call.Name, _tokens.Count(result.Content));
                            }

                            var resultMeta = new Dictionary<string, string>
                            {
                                ["id"] = call.Id,
                                ["name"] = call.Name,
                                ["ok"] = result.Ok ? "true" : "false",
                            };
                            if (evidence[i] is { } check)
                            {
                                resultMeta["checkKind"] = "http-status-v1";
                                resultMeta["checkTarget"] = check.Target;
                                resultMeta["checkStatus"] = check.Status.ToString(System.Globalization.CultureInfo.InvariantCulture);
                                if (mixedTargets.Contains(check.Target))
                                    resultMeta["checkBatchMixed"] = "true";
                            }
                            await _session.AppendAsync(
                                Event(SessionEventKind.ToolResult, item.Source, result.Content, item, resultMeta),
                                CancellationToken.None).ConfigureAwait(false);
                            reportAccepted |= item.Source == InputSource.Agent && call.Name == TaskReportTool.ToolName && result.Ok;

                            // Counted here, not in the tool: `Ok == false` means the call did not happen the way
                            // it was asked to. A command that ran and exited non-zero is a *result*, not a broken
                            // tool.
                            if (!result.Ok)
                            {
                                // The item id rides along so a summary row can be tied to the ToolResult event
                                // in the session log. The queue log is not that record: a tool failing does not
                                // finish the turn, so the item stays Running and has no finishedAt at all.
                                _failures?.Record(
                                    call.Name,
                                    ToolFailureReason.From(result.Content),
                                    result.Content,
                                    _clock.GetUtcNow(),
                                    item.ItemId);
                            }

                            conversation.Add(new LlmMessage("tool", result.Content, ToolCallId: call.Id, Name: call.Name));

                            // Pictures a tool returned ride in a user message: the tool role carries text only,
                            // and the model has to see the image as an image. The bytes are not in the log — the
                            // result body names the media id, and the request carries the data URI.
                            if (result.Images is { Count: > 0 })
                            {
                                conversation.Add(new LlmMessage(
                                    "user",
                                    $"以下是工具 '{call.Name}' 返回的图片（共 {result.Images.Count} 张）。",
                                    Images: result.Images));
                            }
                        }
                        fileRetryBlocked |= response.ToolCalls.Select((call, i) => (call, result: results[i]))
                            .Any(pair => (pair.call.Name is "file_write" or "file_edit") && StopsFileRetry(pair.result));
                        // Once dispatched, record every outcome even if the caller canceled: completed side
                        // effects must not disappear from the session, and unfinished ones remain uncertain.
                        ct.ThrowIfCancellationRequested();
                        // A delegated turn must stop before the model can retry a refusal or uncertain side effect.
                        if (item.Source == InputSource.Agent && fileRetryBlocked)
                        {
                            reason = TurnEndReason.Completed;
                            break;
                        }
                    }

                    await _session.AppendAsync(Event(SessionEventKind.StepEnd, item.Source, $"step {steps}", item), ct)
                        .ConfigureAwait(false);

                    if (reportAccepted)
                    {
                        reason = TurnEndReason.Completed;
                        break;
                    }

                    if (response.ToolCalls.Count == 0)
                    {
                        reason = response.FinishReason == "length" ? TurnEndReason.MaxTokens : TurnEndReason.Completed;
                        break;
                    }

                    if (response.FinishReason == "length")
                    {
                        reason = TurnEndReason.MaxTokens;
                        break;
                    }
                }

                if (steps >= budget && !reportAccepted)
                {
                    // Budget exhausted with work still pending: still a budget reason, tagged for diagnosis.
                    reason = TurnEndReason.MaxTokens;
                    ctx.Extras["turn.detail"] = "step-limit";
                }

                await RunPhaseAsync(AgentPhase.PostResponse, ctx, ct).ConfigureAwait(false);
            }

            var endMeta = new Dictionary<string, string> { ["reason"] = reason };
            if (ctx.Extras.TryGetValue("turn.detail", out var detail))
            {
                endMeta["detail"] = detail;
            }

            var turnEndSeq = await _session.AppendAsync(
                Event(SessionEventKind.TurnEnd, item.Source, $"turn {reason}", item, endMeta), ct).ConfigureAwait(false);
            turnEnded = true;

            // Durability barrier for the whole turn: a turn that cannot be committed must not be reported as
            // successful, regardless of the store's append mode.
            await _session.FlushAsync(ct).ConfigureAwait(false);

            return new TurnResult(reason, steps, assistantMessages, toolCalls, turnStartSeq, turnEndSeq);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!turnEnded)
            {
                await AppendTurnEndBestEffortAsync(item, TurnEndReason.Aborted, ctx, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            ctx.Error = ex.Message;
            await RunPhaseAsync(AgentPhase.OnError, ctx, CancellationToken.None).ConfigureAwait(false);

            if (!turnEnded)
            {
                // The error text goes into the session so the failure is visible.
                // Both appends are best-effort: a faulted store must not mask the original exception.
                try
                {
                    await _session.AppendAsync(
                        Event(SessionEventKind.System, item.Source, $"error: {ex.Message}", item, ErrorMetaOf(ex)),
                        CancellationToken.None).ConfigureAwait(false);
                    await AppendTurnEndBestEffortAsync(item, TurnEndReason.Error, ctx, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception appendFailure)
                {
                    Console.Error.WriteLine($"turn error path could not be recorded: {appendFailure.Message}");
                }
            }

            throw;
        }
        finally
        {
            // A turn that ends any other way (error, cancel, no text at all) must not leave a live fragment
            // on screen: the log is the record, and it has nothing to show.
            _stream?.OnAssistantCompleted(item.ItemId);
            await RunPhaseAsync(AgentPhase.Finally, ctx, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task AppendTurnEndBestEffortAsync(
        InputItem item,
        string reason,
        HookContext ctx,
        CancellationToken ct)
    {
        var meta = new Dictionary<string, string> { ["reason"] = reason };
        if (ctx.Extras.TryGetValue("turn.detail", out var detail))
        {
            meta["detail"] = detail;
        }

        await _session.AppendAsync(Event(SessionEventKind.TurnEnd, item.Source, $"turn {reason}", item, meta), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The parts of a model failure that do not fit on one line: what kind, and the id to quote.
    ///
    /// <para>
    /// Kept in the event's meta rather than folded into the body, because the body is what a reader scans
    /// and these are what a reader looks up. Null for anything that is not a model failure.
    /// </para>
    /// </summary>
    private static IReadOnlyDictionary<string, string>? ErrorMetaOf(Exception error)
    {
        if (error is not ModelCallFailure failure)
        {
            return null;
        }

        var meta = new Dictionary<string, string>
        {
            ["error.kind"] = failure.Kind.ToString().ToLowerInvariant(),
            ["error.what"] = failure.What,
            ["error.reason"] = failure.Reason,
            ["error.next"] = failure.NextStep,
        };

        if (failure.RequestId is not null)
        {
            // The id is what the provider's support asks for first; without it a report is unactionable.
            meta["error.requestId"] = failure.RequestId;
        }

        return meta;
    }

    private async Task<HookOutcome> RunPhaseAsync(AgentPhase phase, HookContext ctx, CancellationToken ct)
    {
        return await _hooks.RunAsync(phase, ctx, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatches all tool calls with bounded parallelism, then returns results in <b>model order</b>.
    /// Governance runs before every dispatch: deny is a result, not an exception.
    /// </summary>
    private async Task<IReadOnlyList<ToolResult>> ExecuteToolsAsync(
        IReadOnlyList<LlmToolCall> calls,
        CancellationToken ct,
        bool fileRetryBlocked, int resultCap)
    {
        // One budget for the dispatch rather than one per call: see ToolDispatchTimeout. It also covers the
        // approval wait, so a step cannot sit on a question that nobody is going to answer.
        using var dispatch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dispatch.CancelAfter(_options.ToolDispatchTimeout);
        var token = dispatch.Token;

        var gate = new SemaphoreSlim(Math.Max(1, _options.MaxParallelToolCalls));
        var tasks = new Task<ToolResult>[calls.Count];
        var starts = new bool[calls.Count];
        var startsLock = new object();

        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            if (fileRetryBlocked && (call.Name is "file_write" or "file_edit"))
            {
                tasks[i] = Task.FromResult(FileWriteAudit(null, "blocked", "not_started"));
                continue;
            }
            var index = i;
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    return await ExecuteMeasuredAsync(call, token, starts, startsLock, index, resultCap).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, CancellationToken.None);
        }

        var all = Task.WhenAll(tasks);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), canceled);

        try
        {
            // Bounded <i>wait</i>, not just a cancelled token. Cancelling asks a tool to stop; it does not make
            // a tool parked on something unbounded come back, and `Task.WhenAll` returns only when the slowest
            // call does. So the aggregate is waited on alongside the clock: whichever arrives first decides.
            // The aggregate also owns the gate's lifetime, including after a bounded wait returns.
            var finished = await Task.WhenAny(
                all,
                Task.Delay(_options.ToolDispatchTimeout, CancellationToken.None),
                canceled.Task).ConfigureAwait(false);

            if (finished != all || ct.IsCancellationRequested)
            {
                // Freeze the start boundary before taking the snapshot. A late approval or a queued
                // call cannot begin a side effect after it has been reported as not started.
                dispatch.Cancel();
                foreach (var task in tasks)
                {
                    Forget(task);
                }

                lock (startsLock)
                {
                    return Settled(tasks, calls, starts, ct.IsCancellationRequested
                        ? "canceled"
                        : $"timeout after {_options.ToolDispatchTimeout.TotalSeconds:0}s");
                }
            }

            await all.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (startsLock)
            {
                return Settled(tasks, calls, starts, ct.IsCancellationRequested
                    ? "canceled"
                    : $"timeout after {_options.ToolDispatchTimeout.TotalSeconds:0}s");
            }
        }
        finally
        {
            _ = DisposeGateWhenCompleteAsync(all, gate);
        }

        return Settled(tasks, calls, starts, "no result");
    }

    internal static async Task DisposeGateWhenCompleteAsync(Task all, SemaphoreSlim gate)
    {
        try
        {
            await all.ConfigureAwait(false);
        }
        catch
        {
            // The dispatch observes its own failures; after a timeout this also observes the aggregate.
        }
        finally
        {
            gate.Dispose();
        }
    }

    /// <summary>
    /// Keeps a tool call that will not finish from resurfacing as an unobserved task exception. Deliberately
    /// not awaited: the dispatch has moved on.
    /// </summary>
    private static void Forget(Task abandoned) =>
        abandoned.ContinueWith(
            static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>Reads results in <b>model order</b> — completion order is irrelevant to the conversation.</summary>
    private static IReadOnlyList<ToolResult> Settled(Task<ToolResult>[] tasks, IReadOnlyList<LlmToolCall> calls, bool[] starts, string missing)
    {
        var results = new List<ToolResult>(calls.Count);
        for (var i = 0; i < tasks.Length; i++)
        {
            results.Add(tasks[i].IsCompletedSuccessfully
                ? tasks[i].Result
                : calls[i].Name is "file_write" or "file_edit"
                    ? FileWriteAudit(null, "unknown", starts[i] ? "unconfirmed" : "not_started")
                    : new ToolResult(false, starts[i]
                        ? $"{missing}; status unconfirmed, the operation may still complete; verify before retrying: {calls[i].Name}"
                        : $"{missing}; tool was not started: {calls[i].Name}"));
        }

        return results;
    }

    private async Task<ToolResult> ExecuteMeasuredAsync(LlmToolCall call, CancellationToken ct, bool[] starts, object startsLock, int index, int resultCap)
    {
        var measure = ToolMetrics.DurationEnabled;
        var started = measure ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
            return await ExecuteOneAsync(call, ct, starts, startsLock, index, resultCap).ConfigureAwait(false);
        }
        finally
        {
            if (measure)
                ToolMetrics.RecordDuration(call.Name, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private async Task<ToolResult> ExecuteOneAsync(LlmToolCall call, CancellationToken ct, bool[] starts, object startsLock, int index, int resultCap)
    {
        if (call.Name is "file_write" or "file_edit")
        {
            if (_tools.Find(call.Name) is not IPreparedFileWriteTool writer)
                return FileWriteAudit(null, "not_requested", "not_started");
            return await ExecuteFileWriteAsync(writer, call, ct, starts, startsLock, index).ConfigureAwait(false);
        }

        var tool = _tools.Find(call.Name);
        if (tool is null)
        {
            return new ToolResult(false, $"unknown tool: {call.Name}");
        }

        var decision = _governance.Decide(call.Name, call.ArgumentsJson);
        var acceptedApproval = false;
        switch (decision.Decision)
        {
            case ToolDecision.Deny:
                return new ToolResult(false, $"denied: {decision.Reason}");

            case ToolDecision.Ask:
                // Bounded here as well as in the handler: a caller that injected a handler without its own clock
                // must not be able to park the dispatch indefinitely.
                bool approved;
                using (var question = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    question.CancelAfter(_options.ApprovalTimeout);
                    var measureApproval = ToolMetrics.ApprovalWaitEnabled;
                    var approvalStarted = measureApproval ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    Task<bool>? approvalTask = null;
                    try
                    {
                        approvalTask = _approval.RequestAsync(call.Name, call.ArgumentsJson, question.Token);
                        approved = await approvalTask.WaitAsync(question.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (question.IsCancellationRequested)
                    {
                        // The handler may ignore cancellation and fail after we stop waiting.
                        if (approvalTask is not null) Forget(approvalTask);
                        return new ToolResult(false, "approval canceled or timed out; tool was not started");
                    }
                    finally
                    {
                        if (measureApproval)
                            ToolMetrics.RecordApprovalWait(call.Name, System.Diagnostics.Stopwatch.GetElapsedTime(approvalStarted).TotalMilliseconds);
                    }

                    if (question.IsCancellationRequested)
                    {
                        return new ToolResult(false, "approval canceled or timed out; tool was not started");
                    }
                }

                if (!approved)
                {
                    return new ToolResult(false, $"approval denied: {decision.Reason}");
                }

                acceptedApproval = true;
                break;

            case ToolDecision.Allow:
                break;

            default:
                return new ToolResult(false, "denied: unknown governance decision");
        }
        if (decision.IsStillAuthorized is { } isStillAuthorized && !isStillAuthorized())
            return new ToolResult(false, "denied: authorization changed before the tool started");
        // Synchronize the last cancellation check with the dispatch snapshot.
        lock (startsLock)
        {
            ct.ThrowIfCancellationRequested();
            if (acceptedApproval && _approval is IAcceptedApprovalHandler accepted)
                accepted.Accept(call.Name, call.ArgumentsJson, decision.IsStillAuthorized);
            starts[index] = true;
        }

        // A tool with a time budget of its own is given that budget (never less than the default), so the runner
        // does not cancel it just before it would have returned.
        var limit = tool is ITimedTool timed && timed.Timeout > _options.ToolTimeout ? timed.Timeout : _options.ToolTimeout;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);

        try
        {
            using var authorization = ToolExecutionAuthorization.Enter(decision.IsStillAuthorized, ApproveResolvedAsync);
            return tool is IResultBudgetTool budgeted
                ? await budgeted.InvokeAsync(call.ArgumentsJson, resultCap, _tokens, timeout.Token).ConfigureAwait(false)
                : await tool.InvokeAsync(call.ArgumentsJson, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Per-tool timeout: fed back as a result, the turn continues.
            return new ToolResult(false, $"timeout after {limit.TotalSeconds:0.#}s; status unconfirmed, verify before retrying");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex)
        {
            return new ToolResult(false, $"error: {ex.Message}");
        }

        async Task<bool> ApproveResolvedAsync(string arguments, CancellationToken token)
        {
            ToolExecutionAuthorization.ThrowIfChanged();
            var resolved = _governance.DecideResolved(call.Name, arguments);
            if (resolved.Decision == ToolDecision.Deny) return false;
            if (resolved.Decision == ToolDecision.Ask)
            {
                // Waiting for the person does not use the execution budget. Rearm it before the tool can mutate.
                timeout.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
                try
                {
                    using var question = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
                    question.CancelAfter(_options.ApprovalTimeout);
                    var request = _approval.RequestAsync(call.Name, arguments, question.Token);
                    try
                    {
                        if (!await request.WaitAsync(question.Token).ConfigureAwait(false)) return false;
                    }
                    catch (OperationCanceledException) when (question.IsCancellationRequested)
                    {
                        Forget(request);
                        return false;
                    }
                }
                finally
                {
                    timeout.CancelAfter(limit);
                }
            }
            return resolved.IsStillAuthorized?.Invoke() != false;
        }
    }

    private async Task<ToolResult> ExecuteFileWriteAsync(IPreparedFileWriteTool writer, LlmToolCall call,
        CancellationToken ct, bool[] starts, object startsLock, int index)
    {
        var decision = _governance.Decide(call.Name, "{}");
        if (decision.Decision is not (ToolDecision.Allow or ToolDecision.Ask))
            return FileWriteAudit(null, "not_requested", "denied");
        string? target = null;
        var approval = "not_requested";

        try
        {
            using var operation = writer.Prepare(call.ArgumentsJson, ct);
            target = operation.TargetPath;
            if (decision.Decision == ToolDecision.Ask)
            {
                using var question = CancellationTokenSource.CreateLinkedTokenSource(ct);
                question.CancelAfter(_options.ApprovalTimeout);
                var measure = ToolMetrics.ApprovalWaitEnabled;
                var started = measure ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                Task<bool>? pending = null;
                bool approved;
                try
                {
                    pending = _approval.RequestAsync(call.Name, operation.ApprovalJson, question.Token);
                    approval = "pending";
                    approved = await pending.WaitAsync(question.Token).ConfigureAwait(false);
                    if (question.IsCancellationRequested)
                        return FileWriteAudit(target, "canceled", "not_started");
                }
                catch (OperationCanceledException) when (question.IsCancellationRequested)
                {
                    if (pending is not null) Forget(pending);
                    return FileWriteAudit(target, "canceled", "not_started");
                }
                finally
                {
                    if (measure)
                        ToolMetrics.RecordApprovalWait(call.Name, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }

                if (!approved)
                    return FileWriteAudit(target, "denied", "denied");
                approval = "approved";
            }
            if (decision.IsStillAuthorized is { } authorized && !authorized())
                return FileWriteAudit(target, approval, "denied");
            lock (startsLock)
            {
                ct.ThrowIfCancellationRequested();
                starts[index] = true;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.ToolTimeout);
            var committed = await operation.CommitAsync(timeout.Token).ConfigureAwait(false);
            var status = committed.Ok ? "success"
                : committed.Content.StartsWith("denied:", StringComparison.Ordinal) ? "denied"
                : committed.Content.Contains("status unconfirmed", StringComparison.Ordinal) ? "unconfirmed"
                : "failed";
            return FileWriteAudit(target, approval, status, committed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return FileWriteAudit(target, approval, starts[index] ? "unconfirmed" : "not_started");
        }
        catch (Partner.Core.Agent.Files.FileEditConflictException) when (call.Name == "file_edit")
        {
            return FileWriteAudit(target, approval, "failed");
        }
        catch (Partner.Core.Agent.Files.FileEditMatchException) when (call.Name == "file_edit")
        {
            return FileWriteAudit(target, approval, "failed");
        }
        catch (Exception)
        {
            return FileWriteAudit(target, approval, starts[index] ? "unconfirmed" : "failed");
        }
    }

    private static bool StopsFileRetry(ToolResult result)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(result.Content);
            return json.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == System.Text.Json.JsonValueKind.String
                && status.GetString() is "denied" or "unconfirmed";
        }
        catch (System.Text.Json.JsonException) { return true; }
    }

    private static ToolResult FileWriteAudit(string? target, string approval, string status, ToolResult? committed = null)
    {
        // Only copy the explicitly safe commit metadata, never arbitrary tool text or mutation inputs.
        long? bytes = null;
        string? version = null;
        if (status == "success" && committed is not null)
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(committed.Content);
                var root = json.RootElement;
                if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (root.TryGetProperty("bytes", out var count) && count.ValueKind == System.Text.Json.JsonValueKind.Number && count.TryGetInt64(out var value)) bytes = value;
                    if (root.TryGetProperty("version", out var hash) && hash.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var text = hash.GetString();
                        if (text is { Length: 64 } && text.All(Uri.IsHexDigit)) version = text;
                    }
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return new ToolResult(status == "success", System.Text.Json.JsonSerializer.Serialize(new
        {
            path = target, approval, status, bytes, version,
            message = status == "unconfirmed" ? "verify before retrying"
                : approval == "blocked" ? "not started: previous write was denied or unconfirmed; verify before retrying" : null,
        }));
    }

    private static SessionEvent Event(
        SessionEventKind kind,
        InputSource source,
        string body,
        InputItem item,
        IReadOnlyDictionary<string, string>? meta = null)
    {
        var merged = new Dictionary<string, string>
        {
            ["itemId"] = item.ItemId,
            ["itemSeq"] = item.Seq.ToString(),
        };
        if (kind == SessionEventKind.User && (source is InputSource.Text or InputSource.Voice) && item.EnqueuedAt != default)
        {
            merged[SessionEvent.EnqueuedAtMetaKey] = item.EnqueuedAt.ToString("O", CultureInfo.InvariantCulture);
        }

        if (item.Source == InputSource.Schedule)
        {
            var parts = item.IdempotencyKey.Split(':', 3);
            if (parts.Length == 3 && parts[0] == "schedule" && parts[1].Length > 0)
                merged["scheduleTaskId"] = parts[1];
        }


        if (meta is not null)
        {
            foreach (var pair in meta)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        return new SessionEvent
        {
            Kind = kind,
            Source = source,
            // Verbatim, newlines included: a reply is markdown, and its structure *is* the line breaks. Framing
            // is the serialized record's problem, and the serializer escapes them.
            Body = body,
            Meta = merged,
        };
    }
}
