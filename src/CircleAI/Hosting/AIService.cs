// AIService.cs
//
// Default IAIService implementation. Holds a single QwenTextGenerator for
// the lifetime of the host process so the model isn't reloaded per call.
//
// Threading model:
//   - StartAsync is idempotent and serialised by SemaphoreSlim.
//   - ChatAsync / StreamAsync are safe to call concurrently.
//   - DisposeAsync cancels in-flight stream calls via _shutdownCts.
//
// v2.0 additions:
//   - EnrichSystemPromptAsync — injects device context, RAG snippets, persona
//   - AgenticChatAsync       — loops on tool calls until plain-text response
//   - SubmitFeedbackAsync    — records user feedback signals
//   - Episodic store writes  — exchanges are stored after every ChatAsync

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Core;
using CircleAI.Inference;
using CircleAI.Memory;
using CircleAI.Skills;
using CircleAI.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CircleAI.Hosting;

/// <summary>
/// Long-lived butler service. Loads a Qwen GGUF model once and serves all
/// downstream callers from that single handle.
/// </summary>
public sealed class AIService : IAIService
{
    private readonly AIOptions _options;
    private readonly IModelLoader? _modelLoader;
    private readonly Func<string, IChatGenerator>? _generatorFactory;
    private readonly IModelSelector? _modelSelector;
    private readonly CircleAI.Core.Models.ModelRegistryService? _modelRegistry;

    /// <summary>
    /// Whether a non-chat modality can be served on this device, and how —
    /// a model, a built-in heuristic, or not at all.
    /// </summary>
    /// <remarks>
    /// Hosts should call this BEFORE offering a capability, so an unavailable
    /// one is declined with a reason instead of failing somewhere inside a
    /// runtime that was never given a model. Every model question routes through
    /// the selector; nothing here decides for itself what is installed.
    /// <para>
    /// Returns <see cref="SelectionQuality.Unavailable"/> when no registry was
    /// supplied — without a catalogue there is nothing to select from, and
    /// claiming otherwise would be a guess.
    /// </para>
    /// </remarks>
    /// <param name="modality">The capability being considered.</param>
    /// <param name="probe">Device snapshot; taken fresh when omitted.</param>
    public ModalityPlan PlanFor(ModelModality modality, DeviceProbe? probe = null)
    {
        if (_modelRegistry is null)
            return new ModalityPlan(SelectionQuality.Unavailable, null,
                "no model registry is wired, so no model of any modality can be selected");

        var device = probe
            ?? (_options.DeviceContext is DefaultDeviceContext d ? d.BuildProbe() : DeviceProbe.Snapshot());

        return new SpeechModelSelector(_modelRegistry).PlanFor(device, modality);
    }
    private readonly ILogger<AIService> _logger;

    // Resolved at StartAsync time so the rest of the lifecycle (download,
    // generator factory, warmup) sees the same model the observer was told
    // about. Cached so IsReady / ChatAsync don't re-select after a restart.
    private string? _resolvedModelId;
    private DeviceTier _resolvedDeviceTier = DeviceTier.Desktop;
    private bool _autoSelected;

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private CancellationTokenSource _shutdownCts = new();

    private IChatGenerator? _generator;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// Whether any turn has asked for tools yet. Once true it stays true.
    /// </summary>
    /// <remarks>
    /// See the note where this is set, in PrepareMessagesAsync. It exists so the
    /// system message stops changing between turns: the tool block is decided per
    /// question but LIVES in the per-conversation prefix, and every flip cost a
    /// full re-prefill of the whole conversation — 36 seconds, measured. A brain
    /// that keeps its system turns on disk (<see cref="IReadingGenerator"/>) pays
    /// no such thing, and is never latched.
    /// </remarks>
    private bool _toolsLatched;

    /// <summary>
    /// Which tools have entered this conversation's prefix. Grows, never shrinks.
    /// </summary>
    /// <remarks>
    /// Names rather than definitions, because the bridge owns the definitions
    /// and may hand back fresh instances; the name is what identifies a
    /// capability across turns.
    /// </remarks>
    private readonly HashSet<string> _latchedTools = new(StringComparer.Ordinal);

    // Neuron — two-slot residency (opt-in via AIOptions.Router). _generator above
    // is the always-warm generalist floor; _slots owns one evictable specialist.
    private Neuron.ResidentSlotManager? _slots;
    private long _generalistReservedBytes;

    // RT-04 — brownout plumbing
    private readonly IMemoryPressureSource? _pressureSource;
    private IDisposable? _pressureSub;

    // v2.0 — lazy runtime state
    private PersonaState? _personaCache;
    private RagContextBuilder? _ragBuilder;
    private SkillContextBuilder? _skillContextBuilder;

    // Tool call detection tags (Qwen3 native format).
    private const string ToolCallOpen  = "<tool_call>";
    private const string ToolCallClose = "</tool_call>";

    /// <summary>
    /// Constructs the service. Either <paramref name="modelLoader"/> or
    /// <paramref name="generatorFactory"/> must be able to resolve a model.
    /// </summary>
    public AIService(
        AIOptions options,
        IModelLoader? modelLoader = null,
        Func<string, IChatGenerator>? generatorFactory = null,
        ILogger<AIService>? logger = null)
        : this(options, modelLoader, generatorFactory, modelSelector: null, logger) { }

    /// <summary>
    /// Constructs the service with an <see cref="IModelSelector"/> so the SDK
    /// can auto-resolve <see cref="AIOptions.ModelId"/> via <c>BestFit</c>
    /// when the consumer leaves it null. <c>ServiceCollectionExtensions</c>
    /// wires this overload by default.
    /// </summary>
    public AIService(
        AIOptions options,
        IModelLoader? modelLoader,
        Func<string, IChatGenerator>? generatorFactory,
        IModelSelector? modelSelector,
        ILogger<AIService>? logger = null)
        : this(options, modelLoader, generatorFactory, modelSelector,
               modelRegistry: null, logger) { }

    /// <summary>
    /// Constructs the service with an <see cref="IModelSelector"/> AND a
    /// <see cref="CircleAI.Core.Models.ModelRegistryService"/>, enabling
    /// upgrade detection via <see cref="CheckForUpgradesAsync"/>.
    /// <c>ServiceCollectionExtensions</c> wires this overload by default.
    /// </summary>
    public AIService(
        AIOptions                                       options,
        IModelLoader?                                   modelLoader,
        Func<string, IChatGenerator>?                   generatorFactory,
        IModelSelector?                                 modelSelector,
        CircleAI.Core.Models.ModelRegistryService?      modelRegistry,
        ILogger<AIService>?                             logger = null)
        : this(options, modelLoader, generatorFactory, modelSelector,
               modelRegistry, memoryPressureSource: null, logger) { }

    /// <summary>
    /// (RT-04) Construct with a memory-pressure source. When the source
    /// raises <see cref="MemoryPressureLevel.Critical"/> the service hot-swaps
    /// the running generator to the next entry in the fallback chain.
    /// </summary>
    public AIService(
        AIOptions                                       options,
        IModelLoader?                                   modelLoader,
        Func<string, IChatGenerator>?                   generatorFactory,
        IModelSelector?                                 modelSelector,
        CircleAI.Core.Models.ModelRegistryService?      modelRegistry,
        IMemoryPressureSource?                          memoryPressureSource,
        ILogger<AIService>?                             logger = null)
    {
        _options          = options ?? throw new ArgumentNullException(nameof(options));
        _modelLoader      = modelLoader;
        _generatorFactory = generatorFactory;
        _modelSelector    = modelSelector;
        _modelRegistry    = modelRegistry;
        _pressureSource   = memoryPressureSource;
        _logger           = logger ?? CircleAI.Core.Logging.CircleLog.LoggerFor<AIService>();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CircleAI.Core.Models.UpgradeInfo>> CheckForUpgradesAsync(
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_modelRegistry is null) return Array.Empty<CircleAI.Core.Models.UpgradeInfo>();

        // Resolved, not ModelStorageDirectory directly. This method used to read
        // ONLY that property while the loader defaulted to ModelStorageDir, so a
        // host that set the other one had upgrade detection silently scan the
        // wrong directory — or, when it was null, return "no upgrades" forever
        // while models sat happily downloaded somewhere else.
        var storageDir = _options.ResolvedModelStorageDirectory;

        // Nothing downloaded yet is not an error, and the registry should not be
        // asked to walk a directory that does not exist.
        if (string.IsNullOrWhiteSpace(storageDir) || !System.IO.Directory.Exists(storageDir))
            return Array.Empty<CircleAI.Core.Models.UpgradeInfo>();

        try
        {
            return await _modelRegistry
                .CheckForUpgradesAsync(storageDir, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Butler upgrade check failed; treating as no upgrades.");
            return Array.Empty<CircleAI.Core.Models.UpgradeInfo>();
        }
    }

    /// <inheritdoc />
    public bool IsReady => _started && _generator is not null && !_disposed;

    /// <summary>
    /// The model id the generalist floor resolved at <see cref="StartAsync"/> —
    /// surfaced by <see cref="Neuron.NeuronNode.EngineLabel"/>. <c>null</c> until
    /// the service has started (or when a raw <see cref="AIOptions.ModelPath"/>
    /// with no id was pinned).
    /// </summary>
    public string? ResolvedModelId => _resolvedModelId;

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_started) return;

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started) return;

            // Apply host-injected native library directory (e.g. Android nativeLibraryDir)
            // before any P/Invoke triggers the DLL resolver callback.
            if (!string.IsNullOrWhiteSpace(_options.NativeLibDir))
                NativeLibraryResolver.OverrideDirectory = _options.NativeLibDir;
            NativeLibraryResolver.EnsureRegistered();

            Step(CircleAI.Assistant.Lifecycle.LoadStep.LoadingWeights);
            var modelPath = await ResolveModelPathAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Butler loading model from {ModelPath}", modelPath);

            // Device-tier defaults: when ContextSize is left null, derive it
            // from the resolved device tier (set in ResolveModelPathAsync
            // when the selector ran; otherwise Desktop default).
            var contextSize = Shared(_options.ContextSize
                ?? DeviceTierDefaults.ContextWindow(_resolvedDeviceTier));

            // THE PERSONA AND THE SAMPLER GO IN BEFORE LOAD, which is the only moment
            // MNN reads them - see QwenTextGenerator's constructor for why the persona
            // must be MNN's system prompt and never a ChatML block of ours.
            // AND THE GENERALIST GOES THROUGH THE SAME ENGINE CHOICE. This site built
            // QwenTextGenerator outright, so even once the engine was wired into
            // BuildGenerator below, the one generator the service loads on START - the
            // brain itself - would still have gone to MNN.
            var generator = _generatorFactory is not null
                ? _generatorFactory(modelPath)
                : BuildByEngine(_resolvedModelId, modelPath, contextSize, ChatCapability.Default);

            if (generator is null)
                throw new InvalidOperationException("Generator factory returned null.");

            _generator = generator;
            _generalistReservedBytes = EstimateModelBytes(modelPath);
            if (_options.Router is not null)
                _slots ??= new Neuron.ResidentSlotManager(_generalistReservedBytes, ProbeDevice);

            if (_options.WarmOnStart)
            {
                // A FAILED WARM-UP IS A FAILED START. This used to log "warm-up failed;
                // continuing anyway" and report ready - so a model whose first prefill
                // had already failed was announced as answering, and the first person
                // to ask found out. Now the generator is let go and the start throws.
                Step(CircleAI.Assistant.Lifecycle.LoadStep.Warming);
                try { await WarmUpAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Butler warm-up failed; the brain is not ready.");
                    _generator = null;
                    (generator as IDisposable)?.Dispose();
                    throw new InvalidOperationException("The model loaded but its first answer failed: " + ex.Message, ex);
                }
            }

            _started = true;
            _logger.LogInformation("Butler service ready.");

            // RT-04 — subscribe to platform pressure source. Critical → brownout.
            if (_pressureSource is not null && _pressureSub is null)
            {
                _pressureSub = _pressureSource.Subscribe(async (_, next) =>
                {
                    if (next == MemoryPressureLevel.Critical)
                    {
                        // Evict the specialist first — the generalist is the floor.
                        if (_slots is not null)
                            await _slots.EvictSpecialistAsync().ConfigureAwait(false);
                        await BrownoutAsync(BrownoutReason.MemoryPressure, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                });
            }

            if (_options.WarmOnStart && generator is IToolCallingGenerator && generator is IReadingGenerator reader)
                _ = Task.Run(() => PrimeToolsAsync(reader));

            await FireObserverAsync(o => o.OnStartedAsync(ct), ct).ConfigureAwait(false);

            // Opt-in upgrade check. Hosts that want this off explicitly disable
            // CheckForUpgradesOnStart so the cold-start path stays fast.
            if (_options.CheckForUpgradesOnStart)
            {
                var upgrades = await CheckForUpgradesAsync(ct).ConfigureAwait(false);
                foreach (var u in upgrades)
                {
                    await FireObserverAsync(o => o.OnUpgradeAvailableAsync(u, ct), ct)
                        .ConfigureAwait(false);
                }
            }
        }
        finally { _startGate.Release(); }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_disposed) return;

        // Persist persona before teardown.
        await TrySavePersonaAsync().ConfigureAwait(false);

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_shutdownCts.IsCancellationRequested)
            {
                try { _shutdownCts.Cancel(); } catch { /* already disposed */ }
            }

            if (_slots is not null)
                await _slots.EvictSpecialistAsync().ConfigureAwait(false);

            if (_generator is IAsyncDisposable adisp)
                await adisp.DisposeAsync().ConfigureAwait(false);
            else
                _generator?.Dispose();

            _generator = null;
            _started = false;
            _personaCache = null;

            _logger.LogInformation("Butler service stopped.");

            await FireObserverAsync(o => o.OnStoppedAsync(CancellationToken.None),
                CancellationToken.None).ConfigureAwait(false);

            if (!_disposed)
            {
                var old = _shutdownCts;
                _shutdownCts = new CancellationTokenSource();
                try { old.Dispose(); } catch { /* already cancelled/disposed */ }
            }
        }
        finally { _startGate.Release(); }
    }

    // ------------------------------------------------------------------
    // RT-04 — Brownout: hot-swap to next-smaller fallback under pressure
    // ------------------------------------------------------------------

    /// <summary>
    /// Hot-swap the running generator to the next entry in its fallback
    /// chain. Drains the current generation gracefully (via shutdownCts
    /// cancellation), disposes the generator, resolves + loads the
    /// fallback, fires <see cref="IAIObserver.OnBrownoutAsync"/>.
    /// No-op when not started, when no fallback exists, or when no
    /// selector/registry is wired. Safe to call concurrently.
    /// </summary>
    public async Task<bool> BrownoutAsync(
        BrownoutReason    reason,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!_started || _generator is null) return false;
        if (_modelSelector is null || string.IsNullOrWhiteSpace(_resolvedModelId))
        {
            _logger.LogDebug("Brownout requested ({Reason}) but no selector or no resolved model — skipped.", reason);
            return false;
        }

        var from = _resolvedModelId!;
        var chain = _modelSelector.ChainFor(from);
        var idx = -1;
        for (var i = 0; i < chain.Count; i++)
            if (string.Equals(chain[i], from, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        if (idx < 0 || idx + 1 >= chain.Count)
        {
            _logger.LogDebug("Brownout requested ({Reason}) but no fallback available from '{From}'.", reason, from);
            return false;
        }
        var to = chain[idx + 1];

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (string.Equals(_resolvedModelId, to, StringComparison.OrdinalIgnoreCase)) return false;

            _logger.LogInformation("Brownout ({Reason}): swapping {From} -> {To}", reason, from, to);

            // Cancel in-flight generations so they drain.
            try { _shutdownCts.Cancel(); } catch { /* already disposed */ }

            if (_generator is IAsyncDisposable adisp) await adisp.DisposeAsync().ConfigureAwait(false);
            else _generator?.Dispose();
            _generator = null;

            var old = _shutdownCts;
            _shutdownCts = new CancellationTokenSource();
            try { old.Dispose(); } catch { }

            _resolvedModelId = to;
            _generator = await BuildGeneratorAsync(to, ct).ConfigureAwait(false);
        }
        finally { _startGate.Release(); }

        await FireObserverAsync(o => o.OnBrownoutAsync(from, to, reason, ct), ct)
            .ConfigureAwait(false);
        return true;
    }

    // ------------------------------------------------------------------
    // Single-turn inference
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public Task<string> AskAsync(string question, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(question);
        // Pass only the user message — PrepareMessagesAsync will inject the
        // enriched system prompt (persona + device context + RAG).
        var messages = new List<ChatMessage>
        {
            new("user", question),
        };
        return ChatAsync(messages, _options.DefaultGenerationOptions, ct);
    }

    /// <inheritdoc />
    public async Task<string> ChatAsync(
        IReadOnlyList<ChatMessage> messages,
        GenerationOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var callOptions = options ?? _options.DefaultGenerationOptions;
        var plain = callOptions?.Plain == true;

        // ANSWERED HERE, WITHOUT THE MODEL. See AIOptions.OverviewAnswer: what
        // this app can do is a fact the host owns, and the model is guessing at
        // it. Before EnsureStartedAsync on purpose - a known answer must not
        // wait thirteen to twenty-three seconds for a cold model to load.
        // NOT FOR A PLAIN CALL: "what can you do" is a sentence to translate there.
        if (!plain && FixedAnswer(messages) is { } canned) return canned;
        await EnsureStartedAsync(ct).ConfigureAwait(false);

        // Determine the user query (last user message) for routing + RAG lookup.
        var userQuery = messages.LastOrDefault(m =>
            string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content
            ?? string.Empty;
        var hasImage = messages.Any(m => m.ImageBytes is not null);

        // Neuron: generalist by default; a specialist may answer when a router is
        // configured. Byte-identical to the single-slot path when Router is null.
        var generator = await SelectSlotAsync(userQuery, hasImage, ct).ConfigureAwait(false);
        if (Blind(generator, hasImage)) return CannotSeeIt;

        var turn = await PrepareTurnAsync(messages, userQuery, plain, generator, ct,
                retrievalQuery: callOptions?.RetrievalQuery, timing: callOptions?.Timing, readWithin: callOptions?.ReadWithin,
                spoken: callOptions?.Spoken == true, conversation: callOptions?.Conversation, answerWithin: callOptions?.AnswerWithin,
                writeCost: callOptions?.WriteCost)
            .ConfigureAwait(false);
        var prepared = turn.Messages;
        var effectiveOptions = callOptions;

        // AND THE CACHE THIS SERVICE WROTE IS THE CACHE IT READS.
        //
        // WarmUpAsync pays the system block's prefill at start-up, where nobody is
        // waiting, with UsePrefixCache = true - and then every real question was
        // answered with options that left it false. The snapshot was written and
        // never read. Measured on a P30 on 2026-10-03: CIRCLEAI-KV prefix-miss
        // cache=off on a turn whose prefill was 26,256 ms.
        //
        // HERE RATHER THAN ON THE HOST'S OPTIONS, because a host should not have to
        // know that this service keeps a cache in order to benefit from it. A
        // caller who passes their own GenerationOptions keeps every other choice
        // they made; only this one is turned on.
        effectiveOptions = turn.With((effectiveOptions ?? new GenerationOptions()).WithPrefixCache());

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);

        var correlationId = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var response = await generator
            .GenerateAsync(prepared, effectiveOptions, linked.Token)
            .ConfigureAwait(false);
        sw.Stop();

        // Store exchange in episodic memory (fire-and-forget with error isolation).
        // A plain call is a service performed on text, not something the person said.
        if (!plain) _ = TryStoreEpisodeAsync(userQuery, response, ct);

        await FireObserverAsync(o => o.OnChatCompletedAsync(
            new AIChatEvent(correlationId, prepared, response, sw.Elapsed, DateTimeOffset.UtcNow),
            ct), ct).ConfigureAwait(false);

        return response;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> StreamAsync(
        IReadOnlyList<ChatMessage> messages,
        GenerationOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var callOptions = options ?? _options.DefaultGenerationOptions;
        var plain = callOptions?.Plain == true;

        // ANSWERED HERE, WITHOUT THE MODEL - see ChatAsync. One chunk and done,
        // which is what a streaming caller sees for any short answer anyway.
        if (!plain && FixedAnswer(messages) is { } canned)
        {
            yield return canned;
            yield break;
        }
        await EnsureStartedAsync(ct).ConfigureAwait(false);

        var userQuery = messages.LastOrDefault(m =>
            string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content
            ?? string.Empty;
        var hasImage = messages.Any(m => m.ImageBytes is not null);

        // Neuron slot selection (generalist unless a router routes to a specialist).
        var generator = await SelectSlotAsync(userQuery, hasImage, ct).ConfigureAwait(false);
        if (Blind(generator, hasImage))
        {
            yield return CannotSeeIt;
            yield break;
        }

        // ONLY A BRAIN THAT READS CAN READ AHEAD: any other would answer half a question.
        var justRead = callOptions?.JustRead == true;
        if (justRead && generator is not IReadingGenerator) yield break;

        var turn = await PrepareTurnAsync(messages, userQuery, plain, generator, ct,
                retrievalQuery: callOptions?.RetrievalQuery, timing: callOptions?.Timing, readWithin: callOptions?.ReadWithin,
                justRead: justRead, spoken: callOptions?.Spoken == true, conversation: callOptions?.Conversation,
                answerWithin: callOptions?.AnswerWithin, writeCost: callOptions?.WriteCost)
            .ConfigureAwait(false);
        var prepared = turn.Messages;
        var effectiveOptions = callOptions;

        // AND THE CACHE THIS SERVICE WROTE IS THE CACHE IT READS.
        //
        // WarmUpAsync pays the system block's prefill at start-up, where nobody is
        // waiting, with UsePrefixCache = true - and then every real question was
        // answered with options that left it false. The snapshot was written and
        // never read. Measured on a P30 on 2026-10-03: CIRCLEAI-KV prefix-miss
        // cache=off on a turn whose prefill was 26,256 ms.
        //
        // HERE RATHER THAN ON THE HOST'S OPTIONS, because a host should not have to
        // know that this service keeps a cache in order to benefit from it. A
        // caller who passes their own GenerationOptions keeps every other choice
        // they made; only this one is turned on.
        effectiveOptions = turn.With((effectiveOptions ?? new GenerationOptions()).WithPrefixCache());

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);

        var correlationId = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var tokenCount = 0;
        var firstToken = true;
        var sb = new StringBuilder();

        await foreach (var piece in generator.StreamAsync(prepared, effectiveOptions, linked.Token)
            .ConfigureAwait(false))
        {
            if (firstToken)
            {
                firstToken = false;
                await FireObserverAsync(o => o.OnStreamStartedAsync(
                    new AIStreamEvent(correlationId, prepared, sw.Elapsed, 0, DateTimeOffset.UtcNow),
                    ct), ct).ConfigureAwait(false);
            }

            sb.Append(piece);
            tokenCount++;
            yield return piece;
        }

        sw.Stop();

        // Store the full streamed response episodically - never a plain call's (see ChatAsync),
        // and never half a question.
        if (justRead) yield break;
        if (!plain) _ = TryStoreEpisodeAsync(userQuery, sb.ToString(), ct);

        await FireObserverAsync(o => o.OnStreamCompletedAsync(
            new AIStreamEvent(correlationId, prepared, sw.Elapsed, tokenCount, DateTimeOffset.UtcNow),
            ct), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streaming variant that preserves the REASONING/CONTENT tag instead of
    /// discarding the model's thinking.
    /// <para>
    /// <see cref="StreamAsync"/> calls <c>IChatGenerator.StreamAsync</c>, which
    /// filters <c>&lt;think&gt;…&lt;/think&gt;</c> out for back-compat — so a host
    /// wired to it can never show reasoning, no matter what the model emits.
    /// This calls <c>StreamFragmentsAsync</c> instead and passes the tag through,
    /// letting a UI render thinking separately from the answer.
    /// </para>
    /// <para>
    /// Only reasoning-capable models (the Qwen3 ladder) emit Reasoning
    /// fragments; for others the default generator implementation tags
    /// everything Content, so this degrades to <see cref="StreamAsync"/>'s
    /// behaviour rather than breaking.
    /// </para>
    /// </summary>
    public async IAsyncEnumerable<ChatFragment> StreamFragmentsAsync(
        IReadOnlyList<ChatMessage> messages,
        GenerationOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var effectiveOptions = options ?? _options.DefaultGenerationOptions;
        var plain = effectiveOptions?.Plain == true;

        // ANSWERED HERE, WITHOUT THE MODEL - see ChatAsync. Tagged Content, not
        // Reasoning: there was no thinking to show.
        if (!plain && FixedAnswer(messages) is { } canned)
        {
            yield return new ChatFragment(ChatFragmentKind.Content, canned);
            yield break;
        }
        await EnsureStartedAsync(ct).ConfigureAwait(false);

        var userQuery = messages.LastOrDefault(m =>
            string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content
            ?? string.Empty;
        var hasImage = messages.Any(m => m.ImageBytes is not null);

        var generator = await SelectSlotAsync(userQuery, hasImage, ct).ConfigureAwait(false);
        if (Blind(generator, hasImage))
        {
            yield return new ChatFragment(ChatFragmentKind.Content, CannotSeeIt);
            yield break;
        }
        var turn = await PrepareTurnAsync(messages, userQuery, plain, generator, ct, readWithin: effectiveOptions?.ReadWithin,
            answerWithin: effectiveOptions?.AnswerWithin, writeCost: effectiveOptions?.WriteCost).ConfigureAwait(false);
        var prepared = turn.Messages;

        // AND THE CACHE THIS SERVICE WROTE IS THE CACHE IT READS.
        //
        // WarmUpAsync pays the system block's prefill at start-up, where nobody is
        // waiting, with UsePrefixCache = true - and then every real question was
        // answered with options that left it false. The snapshot was written and
        // never read. Measured on a P30 on 2026-10-03: CIRCLEAI-KV prefix-miss
        // cache=off on a turn whose prefill was 26,256 ms.
        //
        // HERE RATHER THAN ON THE HOST'S OPTIONS, because a host should not have to
        // know that this service keeps a cache in order to benefit from it. A
        // caller who passes their own GenerationOptions keeps every other choice
        // they made; only this one is turned on.
        effectiveOptions = turn.With((effectiveOptions ?? new GenerationOptions()).WithPrefixCache());

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);

        var correlationId = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var tokenCount = 0;
        var firstToken = true;
        var answer = new StringBuilder();

        await foreach (var fragment in generator
            .StreamFragmentsAsync(prepared, effectiveOptions, linked.Token)
            .ConfigureAwait(false))
        {
            if (firstToken)
            {
                firstToken = false;
                await FireObserverAsync(o => o.OnStreamStartedAsync(
                    new AIStreamEvent(correlationId, prepared, sw.Elapsed, 0, DateTimeOffset.UtcNow),
                    ct), ct).ConfigureAwait(false);
            }

            // Only the ANSWER is remembered — storing the thinking trace as the
            // episode would poison recall with the model's scratchpad.
            if (fragment.Kind == ChatFragmentKind.Content)
                answer.Append(fragment.Text);

            tokenCount++;
            yield return fragment;
        }

        sw.Stop();
        if (!plain) _ = TryStoreEpisodeAsync(userQuery, answer.ToString(), ct);

        await FireObserverAsync(o => o.OnStreamCompletedAsync(
            new AIStreamEvent(correlationId, prepared, sw.Elapsed, tokenCount, DateTimeOffset.UtcNow),
            ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ToolResult> InvokeToolAsync(ToolInvocation invocation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ThrowIfDisposed();

        if (_options.ToolBridge is null)
        {
            var failResult = new ToolResult
            {
                ToolName = invocation.ToolName,
                Success = false,
                Error = "No tool bridge configured.",
            };

            await FireObserverAsync(o => o.OnToolInvokedAsync(
                new AIToolEvent(Guid.NewGuid(), invocation, failResult,
                    TimeSpan.Zero, DateTimeOffset.UtcNow),
                ct), ct).ConfigureAwait(false);

            return failResult;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);

        var correlationId = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var result = await _options.ToolBridge.InvokeAsync(invocation, linked.Token).ConfigureAwait(false);
        sw.Stop();

        await FireObserverAsync(o => o.OnToolInvokedAsync(
            new AIToolEvent(correlationId, invocation, result, sw.Elapsed, DateTimeOffset.UtcNow),
            ct), ct).ConfigureAwait(false);

        return result;
    }

    // ------------------------------------------------------------------
    // v2.0 — Agentic loop
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<string> AgenticChatAsync(
        string prompt, GenerationOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(prompt);
        await EnsureStartedAsync(ct).ConfigureAwait(false);

        // Neuron slot selection for the whole agentic run (prompt has no image).
        var generator = await SelectSlotAsync(prompt, hasImage: false, ct).ConfigureAwait(false);

        // Pinned value wins; otherwise derive from the device tier resolved
        // at StartAsync (defaults to Desktop when no selector ran).
        var maxIter = Math.Max(
            1,
            _options.AgenticMaxIterations
                ?? DeviceTierDefaults.AgenticMaxIterations(_resolvedDeviceTier));
        var effectiveOptions = options ?? _options.DefaultGenerationOptions;

        // AND THE CACHE THIS SERVICE WROTE IS THE CACHE IT READS.
        //
        // WarmUpAsync pays the system block's prefill at start-up, where nobody is
        // waiting, with UsePrefixCache = true - and then every real question was
        // answered with options that left it false. The snapshot was written and
        // never read. Measured on a P30 on 2026-10-03: CIRCLEAI-KV prefix-miss
        // cache=off on a turn whose prefill was 26,256 ms.
        //
        // HERE RATHER THAN ON THE HOST'S OPTIONS, because a host should not have to
        // know that this service keeps a cache in order to benefit from it. A
        // caller who passes their own GenerationOptions keeps every other choice
        // they made; only this one is turned on.
        effectiveOptions = (effectiveOptions ?? new GenerationOptions()).WithPrefixCache();

        // Build conversation history with just the user turn.
        // PrepareMessagesAsync injects the enriched system prompt on every
        // iteration so the model always has fresh persona/device/RAG context.
        var history = new List<ChatMessage>
        {
            new("user", prompt),
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);

        // WHAT THIS ASK'S TOOLS HAVE ALREADY DONE, if it has been run before (ToolJournal).
        var journal = ToolJournal.For(options?.TurnId);

        // THE ANSWER'S TIME IS SPENT AS THE LOOP GOES (2026-12-12). Each pass has what the passes and tools before it left,
        // not the whole again: on StarDust a pass after a web search was sized as if eight minutes were still ahead of it.
        var clock = Stopwatch.StartNew();

        string lastResponse = string.Empty;
        var said = string.Empty;                          // what the last pass wrote before its call
        var fresh = new List<(int At, ToolResult Result)>(); // what the last pass's calls gave back, and where it sits in history
        var retriedMalformed = false;
        for (int iteration = 0; iteration < maxIter; iteration++)
        {
            // forceTools: this IS the tool loop. Whatever the question looks
            // like, a caller who invoked the agentic path has already decided.
            // A generator that takes the tools in its own template is handed them
            // there (and holds its call to their form); any other is told in a note.
            //
            // THE LOOP GIVES NO TIME AND TAKES NONE AWAY: it asked for its tools, and it carries no history but its own
            // calls. Whether a tool turn can afford its tools at all is asked BEFORE the loop (ToolsFitAsync, 2026-12-12):
            // on StarDust three tools' schemas - 618 tokens at two and a half seconds each - were handed to "explain rain"
            // with no question asked, and the turn ran out of time 48 tokens in. The time the answer has left still sizes
            // its notes and its length (AnswerWithin); the retrieval query, the timing and the conversation travel for the
            // same reasons a streamed turn's do.
            var left = Left(options?.AnswerWithin, clock.Elapsed);
            var turn = await PrepareTurnAsync(history, prompt, plain: false, generator, linked.Token, forceTools: true,
                    retrievalQuery: options?.RetrievalQuery, timing: iteration == 0 ? options?.Timing : null,
                    spoken: options?.Spoken == true, conversation: options?.Conversation,
                    answerWithin: left, writeCost: options?.WriteCost)
                .ConfigureAwait(false);

            // WHAT THE TOOLS GAVE BACK IS READ IN THE TIME LEFT (2026-12-12). On StarDust "Do lions purr too?" wrote its
            // answer, called web_search, and the search came back as 318 tokens - thirteen minutes of reading with less than
            // five left - so the answer ran to its end reading it, 80 tokens in. A result that would take more than half of
            // what is left is cut to that, from its end, on a whole sentence, and the model told so; when not even the
            // smallest part of it and a sentence of answer fit, the words already written are the answer, and with none the
            // answer is given without it.
            if (fresh.Count > 0 && left is { } time && turn.ToRead is { } toRead
                && generator is IReadingGenerator { ReadCost: { Ticks: > 0 } readCost } reader
                && readCost * toRead > time * NotesShare)
            {
                var cut = await CutResultsAsync(history, fresh, turn, reader, readCost, time, prompt, generator, options, linked.Token)
                    .ConfigureAwait(false);
                if (cut is null && !string.IsNullOrWhiteSpace(said))
                {
                    CircleAI.Core.Logging.CircleLog.Info("Context", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"tool turn: what the tools gave back cannot be read in the {time.TotalSeconds:F0} s left, so the answer is the {said.Trim().Length} characters written before the call"));
                    lastResponse = said.Trim();
                    break;
                }
                turn = cut ?? await CutResultsAsync(history, fresh, turn, reader, readCost, time, prompt, generator, options,
                    linked.Token, none: true).ConfigureAwait(false) ?? turn;
            }
            fresh.Clear();
            var prepared = turn.Messages;

            var sw = Stopwatch.StartNew();
            // READ AS IT IS WRITTEN, WHERE SOMEBODY IS WAITING FOR IT (GenerationOptions.OnAnswer): a brain that writes its
            // calls in its template's form says so in its opening words, and what cannot be the start of one is handed on.
            var response = options?.OnAnswer is { } onAnswer && generator is IToolCallingGenerator
                ? await StreamPassAsync(generator, prepared, turn.With(effectiveOptions), onAnswer, linked.Token).ConfigureAwait(false)
                : await generator.GenerateAsync(prepared, turn.With(effectiveOptions), linked.Token).ConfigureAwait(false);
            sw.Stop();

            lastResponse = response;

            // Append the assistant turn to history for the next iteration.
            history.Add(new ChatMessage("assistant", response));

            await FireObserverAsync(o => o.OnChatCompletedAsync(
                new AIChatEvent(Guid.NewGuid(), prepared, response, sw.Elapsed, DateTimeOffset.UtcNow),
                ct), ct).ConfigureAwait(false);

            // EVERY CALL IN THE REPLY, NOT JUST THE FIRST. Asked to do two
            // things a model emits two blocks; running one and re-prompting
            // threw the other away, so "remind me at six and text Sipho"
            // quietly became just the reminder.
            // READ AGAINST WHAT IS REGISTERED: the XML form writes every value as
            // text, and a tool that declares a number gets a number.
            var available = await AvailableToolsAsync(linked.Token).ConfigureAwait(false);
            var invocations = ToolCallReader.ReadAll(response, available);

            // A CALL THAT COULD NOT BE READ IS RETRIED ONCE, HELD TO ITS FORM (S6). The reply
            // looked like a tool call and nothing in it parsed: ending here would hand the person
            // a fragment of markup as their answer. The retry spells out the template's own form,
            // and on the C# engine ToolCallGrammar holds every token of it once "<tool_call>" is
            // written. Wolverine hears both halves - that it happened, and whether the retry read.
            if (retriedMalformed)
            {
                retriedMalformed = false;
                CircleAI.Core.Logging.HealthEvents.Raise(MalformedToolCall() with
                {
                    Remedy = CircleAI.Hosting.SelfHealing.Remedies.ToolCallRetry,
                    Worked = invocations.Count > 0,
                });
            }
            else if (invocations.Count == 0 && CircleAI.Assistant.ToolCall.Looks(response))
            {
                if (iteration + 1 < maxIter)
                {
                    retriedMalformed = true;
                    history.Add(new ChatMessage("tool", MalformedToolCallReply));
                    continue;
                }
                CircleAI.Core.Logging.HealthEvents.Raise(MalformedToolCall());   // no turn left to retry in
            }

            if (invocations.Count == 0) break; // No tool call — we're done.

            // THE WORDS THIS PASS WROTE BEFORE ITS CALL: what the person was handed as it was written, and the answer when what
            // the call gives back cannot be read in the time left.
            said = BeforeTheCall(response);

            if (_options.ToolBridge is null)
            {
                // No bridge — append an error result and re-prompt so the model
                // can respond without the tool (graceful degradation).
                foreach (var call in invocations)
                    history.Add(new ChatMessage("tool",
                        $"{{\"tool\": \"{call.ToolName}\", \"error\": \"No tool bridge configured.\"}}"));
                continue;
            }

            foreach (var invocation in invocations)
            {
                // A CALL THAT CANNOT RUN IS A SENTENCE, NOT SILENCE. A tool name
                // that does not exist, or a required argument left out, used to
                // vanish - the loop saw no runnable call and finished, and the
                // model never learned it had got the name wrong. Handed back as
                // a tool result naming the real tools, the next attempt is
                // usually right.
                // AN EMPTY REGISTRY MEANS "UNKNOWN", NOT "NOTHING EXISTS", and
                // gating on it would have disarmed tool calling for a whole
                // class of bridge. IToolBridge documents that an implementation
                // MAY return an empty list from GetAvailableToolsAsync, and
                // AvailableToolsAsync returns empty when the bridge throws - so
                // a bridge that lists nothing and serves everything, or one
                // having a bad minute, would have had every call refused with
                // "No tools are available" while InvokeAsync would have run them
                // perfectly well.
                //
                // Same rule as ImageBudget.Measure returning null: not knowing
                // is not grounds for refusing. Validate when there is something
                // to validate against; otherwise pass it to the bridge, which is
                // what happened before any of this existed.
                if (available.Count > 0 &&
                    !ToolCallReader.IsRunnable(invocation, available, out var problem))
                {
                    _logger.LogInformation(
                        "Tool call \"{Tool}\" rejected: {Problem}", invocation.ToolName, problem);

                    history.Add(new ChatMessage("tool",
                        $"{{\"tool\": {JsonSerializer.Serialize(invocation.ToolName)}, " +
                        $"\"error\": {JsonSerializer.Serialize(problem)}}}"));
                    continue;
                }

                // Execute the tool and append the result. RUNNING A TOOL IS PROGRESS TOO (2026-12-12): the turn says so,
                // and the deadline counts it, where it counted nothing until the next word.
                options?.Timing?.Began("tool");

                // ONCE PER ASK, HOWEVER OFTEN THE ASK IS RUN (2026-12-12; ToolJournal): a call this ask already ran gives its
                // result back, and one that started and never finished is not run again - it may have been done.
                ToolResult toolResult;
                var key = ToolJournal.KeyOf(invocation);
                if (journal?.Find(key) is { } seen)
                {
                    toolResult = ToolJournal.Replay(invocation.ToolName, seen);
                    _logger.LogInformation("Tool call \"{Tool}\" was already {State} for this ask; not run again",
                        invocation.ToolName, seen.Done ? "run" : "started");
                }
                else
                {
                    journal?.Started(key);
                    toolResult = await InvokeToolAsync(invocation, linked.Token).ConfigureAwait(false);
                    journal?.Finished(key, toolResult);
                }

                // WHERE IT SITS, so the next pass can cut it to the time left (CutResultsAsync).
                fresh.Add((history.Count, toolResult));
                history.Add(new ChatMessage("tool", ToolMessage(toolResult)));
            }
            // Loop back to re-prompt with tool results in history.
        }

        // Store the entire agentic exchange as a single episode.
        _ = TryStoreEpisodeAsync(prompt, lastResponse, ct);

        return lastResponse;
    }

    /// <summary>How a brain that takes its tools in its template opens a call.</summary>
    private const string ToolCallOpening = "<tool_call>";

    /// <summary>
    /// One pass of the tool loop, read as it is written: what cannot be the start of a call is handed to
    /// <paramref name="onAnswer"/> at once, the last few characters held back while they still could be. A pass that opens
    /// a call hands on what came before it and nothing after.
    /// </summary>
    private static async Task<string> StreamPassAsync(IChatGenerator generator, IReadOnlyList<ChatMessage> messages,
        GenerationOptions options, Action<string> onAnswer, CancellationToken ct)
    {
        var text = new StringBuilder();
        var shown = 0;
        var calling = false;
        await foreach (var piece in generator.StreamAsync(messages, options, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrEmpty(piece)) continue;
            text.Append(piece);
            if (calling) continue;
            var sofar = text.ToString();
            var at = sofar.IndexOf(ToolCallOpening, StringComparison.Ordinal);
            if (at >= 0)
            {
                calling = true;
                Show(sofar, at);
                continue;
            }
            Show(sofar, sofar.Length - Unsure(sofar));
        }
        if (!calling) Show(text.ToString(), text.Length);
        return text.ToString();

        void Show(string sofar, int upTo)
        {
            if (upTo <= shown) return;
            var part = sofar[shown..upTo];
            shown = upTo;
            try { onAnswer(part); }
            catch { /* a listener that fails costs its own words, never the turn */ }
        }

        // How many of the last characters could still be the start of a call.
        static int Unsure(string sofar)
        {
            for (var n = Math.Min(ToolCallOpening.Length - 1, sofar.Length); n > 0; n--)
                if (sofar.EndsWith(ToolCallOpening[..n], StringComparison.Ordinal)) return n;
            return 0;
        }
    }

    /// <summary>What is left of <paramref name="whole"/> once <paramref name="spent"/> is gone; null when no whole time was given.</summary>
    private static TimeSpan? Left(TimeSpan? whole, TimeSpan spent) =>
        whole is { } all ? (all > spent ? all - spent : TimeSpan.Zero) : null;

    /// <summary>The words a pass wrote before its call, as the template opens one; empty when it opened with the call, or none is found.</summary>
    private static string BeforeTheCall(string response)
    {
        var at = response.IndexOf(ToolCallOpening, StringComparison.Ordinal);
        return at > 0 ? response[..at] : string.Empty;
    }

    /// <summary>
    /// What a tool gave back, as the model reads it - its name and its result, or its error - with the result's text cut to
    /// <paramref name="keep"/> characters when that is given (<see cref="CutWithin"/>; none at all at 0), and the model told
    /// that it was cut. With no <paramref name="keep"/> it is the result whole, as the loop always handed it on.
    /// </summary>
    /// <remarks>
    /// NOTHING, AND CUT, IS WHAT THE 2B ANSWERS BEST (2026-12-16, four questions on the real model): "I was unable to retrieve
    /// the search results. However, I know that lions do not purr" - where 80 characters of the same search had it say there was
    /// no definitive answer, and told of an error it had lions say "mew".
    /// </remarks>
    private static string ToolMessage(ToolResult result, int? keep = null)
    {
        if (!result.Success)
            return $"{{\"tool\": \"{result.ToolName}\", \"error\": {JsonSerializer.Serialize(result.Error)}}}";
        if (keep is not { } most)
            return $"{{\"tool\": \"{result.ToolName}\", \"result\": {JsonSerializer.Serialize(result.Result)}}}";
        var text = ResultText(result);
        var kept = most <= 0 ? string.Empty : CutWithin(text, most);
        return kept.Length >= text.Length
            ? $"{{\"tool\": \"{result.ToolName}\", \"result\": {JsonSerializer.Serialize(text)}}}"
            : $"{{\"tool\": \"{result.ToolName}\", \"result\": {JsonSerializer.Serialize(kept)}, \"cut\": true}}";
    }

    /// <summary>A tool's result as text: a string as it is, anything else as the JSON the model would have read.</summary>
    private static string ResultText(ToolResult result) => result.Success
        ? result.Result switch
        {
            null => string.Empty,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? string.Empty,
            var other => JsonSerializer.Serialize(other),
        }
        : string.Empty;

    /// <summary>
    /// <paramref name="text"/> within <paramref name="keep"/> characters - never fewer than the least worth reading - ending on
    /// a whole sentence or line where one is in reach, else on a whole word.
    /// </summary>
    private static string CutWithin(string text, int keep)
    {
        keep = Math.Max(keep, SmallestNote);
        if (text.Length <= keep) return text;
        if (FirstSentencesWithin(text, keep) is { } sentences) return sentences;
        var space = text.LastIndexOf(' ', keep - 1);
        return (space >= SmallestNote / 2 ? text[..space] : text[..keep]).TrimEnd();
    }

    /// <summary>
    /// The tool turn prepared again with what its last calls gave back cut - each result its share - to what half of
    /// <paramref name="time"/> reads, so the other half writes the answer. Null when not even the smallest part of them and a
    /// sentence of answer fit in <paramref name="time"/> with room for the device to slow (<see cref="Slowing"/>); with
    /// <paramref name="none"/>, the turn with none of them in it. The cut stands in <paramref name="history"/> for the passes after.
    /// </summary>
    /// <remarks>
    /// NONE OF IT, NOT A PART THAT CANNOT BE READ (2026-12-16). With nothing written before the call the smallest part was read
    /// whatever the time, and the answer's end decided. On StarDust on 2026-12-14 and 12-15, hot, it decided before a word was
    /// written: 56 of 66 tokens read, then 48 of 66. Without the result each turn was 34 tokens, and an answer.
    /// </remarks>
    private async Task<PreparedTurn?> CutResultsAsync(List<ChatMessage> history, List<(int At, ToolResult Result)> fresh,
        PreparedTurn turn, IReadingGenerator reader, TimeSpan readCost, TimeSpan time, string prompt, IChatGenerator generator,
        GenerationOptions? options, CancellationToken ct, bool none = false)
    {
        var conversation = options?.Conversation;
        var texts = fresh.Select(f => ResultText(f.Result)).ToList();
        var whole = texts.Sum(t => t.Length);

        // WHAT IS NO LONGER THAN THE LEAST WORTH READING IS READ WHOLE, HOWEVER LITTLE TIME IS LEFT: a sum comes back as two
        // characters, leaving it out saves nothing, and it is what the answer is about. An error has no text to cut.
        var longer = texts.Count(t => t.Length > SmallestNote);
        if (longer == 0) return turn;

        // WHAT THE TURN READS WITH NONE OF THE REST, prepared as the turn was, and with all of it.
        var stubbed = new List<ChatMessage>(history);
        for (var i = 0; i < fresh.Count; i++)
            if (texts[i].Length > SmallestNote) stubbed[fresh[i].At] = new ChatMessage("tool", ToolMessage(fresh[i].Result, keep: 0));
        var bareTurn = await PrepareTurnAsync(stubbed, prompt, plain: false, generator, ct, forceTools: true,
                retrievalQuery: options?.RetrievalQuery, spoken: options?.Spoken == true, conversation: conversation,
                answerWithin: time, writeCost: options?.WriteCost)
            .ConfigureAwait(false);
        var bare = bareTurn.ToRead ?? reader.Unread(bareTurn.Messages, bareTurn.Tools, conversation);
        var total = turn.ToRead ?? reader.Unread(turn.Messages, turn.Tools, conversation);
        var theirs = Math.Max(1, total - bare);
        if (none)
        {
            foreach (var (at, _) in fresh) history[at] = stubbed[at];
            CircleAI.Core.Logging.CircleLog.Info("Context", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"tool turn: what the tools gave back was {whole} characters, {theirs} tokens - about {readCost.TotalSeconds * theirs:F0} s to read with {time.TotalSeconds:F0} s left{HeldTo(reader)} - so none of it is read, and the answer is given without it: the turn reads {bare} tokens"));
            return bareTurn;
        }

        // NOT EVEN THE SMALLEST PART AND A SENTENCE OF ANSWER, WITH ROOM TO SLOW: the caller decides - the words already written,
        // or an answer without it.
        var pace = WritePace(reader, readCost, options?.WriteCost).Pace;
        var least = (int)Math.Ceiling(theirs * Math.Min(1.0, (double)SmallestNote * longer / whole));
        if ((readCost * (bare + least) + pace * SmallestAnswer) * Slowing > time) return null;

        var room = (int)(time * NotesShare / readCost) - bare;
        var keep = (int)Math.Max(0, (long)whole * room / theirs);
        var cut = turn;
        for (var tries = 0; tries < 4; tries++)
        {
            for (var i = 0; i < fresh.Count; i++)
                history[fresh[i].At] = new ChatMessage("tool",
                    ToolMessage(fresh[i].Result, Math.Max(SmallestNote, (int)((long)keep * texts[i].Length / whole))));
            cut = await PrepareTurnAsync(history, prompt, plain: false, generator, ct, forceTools: true,
                    retrievalQuery: options?.RetrievalQuery, spoken: options?.Spoken == true, conversation: conversation,
                    answerWithin: time, writeCost: options?.WriteCost)
                .ConfigureAwait(false);
            if (cut.ToRead is not { } reads || readCost * reads <= time * NotesShare || keep <= SmallestNote) break;
            keep = Math.Max(SmallestNote, keep * 4 / 5);
        }

        CircleAI.Core.Logging.CircleLog.Info("Context", string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"tool turn: what the tools gave back was {whole} characters, {theirs} tokens - about {readCost.TotalSeconds * theirs:F0} s to read with {time.TotalSeconds:F0} s left{HeldTo(reader)} - so it is cut to about {Math.Min(whole, Math.Max(SmallestNote, keep))} characters, and the turn reads {cut.ToRead ?? -1} tokens"));
        return cut;
    }

    /// <summary>
    /// How much slower a device may get while it reads and answers than it was when the turn was planned, kept in hand before a
    /// tool's result is read: a watch at work warms.
    /// </summary>
    /// <remarks>
    /// StarDust's first heat step, 2026-12-16: from 1709 MHz to 1363, and 1.24 times as long for each token written. The share
    /// an answer's sentences are allowed for the same reason (<see cref="SentenceStop.Allowance"/>).
    /// </remarks>
    private const double Slowing = SentenceStop.Allowance;

    /// <summary>What the log says of a processor held back, where the brain says: nothing when it runs at its full speed.</summary>
    private static string HeldTo(IReadingGenerator reader) => reader.SpeedAllowed switch
    {
        null => ", the processor's limit not known",
        < 0.995 and var share => string.Create(System.Globalization.CultureInfo.InvariantCulture, $", the processor held to {share * 100:F0}% of its speed"),
        _ => string.Empty,
    };

    /// <inheritdoc />
    /// <remarks>
    /// THE TOOL LOOP'S OWN FIRST TURN, PREPARED AND FITTED, AND NOTHING SENT. The same preparation
    /// the loop makes - forced tools, the brain's own reading cost - so the answer cannot disagree
    /// with what the loop would have offered. A brain that does not take tools in its own template,
    /// or cannot say what reading costs, keeps its tools: there is nothing to measure them against.
    /// <para>
    /// THE TOOLS HAVE WHAT NOTES HAVE: half the answer's whole time (<see cref="GenerationOptions.AnswerWithin"/>),
    /// not the three seconds a first word has. A tool turn asked for its tools, and on the P30 a block nobody has read
    /// yet is a minute and a quarter it can afford; on StarDust it is twenty-five minutes it cannot, until the block
    /// has been read in the gaps. With no whole time given, the first word's time decides, as before.
    /// </para>
    /// </remarks>
    public async Task<bool> ToolsFitAsync(string prompt, GenerationOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(prompt);
        await EnsureStartedAsync(ct).ConfigureAwait(false);

        var generator = await SelectSlotAsync(prompt, hasImage: false, ct).ConfigureAwait(false);
        if (generator is not IToolCallingGenerator || generator is not IReadingGenerator { ReadCost.Ticks: > 0 })
            return true;

        var within = options?.AnswerWithin is { } whole ? whole * NotesShare : options?.ReadWithin;
        var turn = await PrepareTurnAsync(new List<ChatMessage> { new("user", prompt) }, prompt, plain: false, generator, ct,
                forceTools: true, retrievalQuery: options?.RetrievalQuery, readWithin: within,
                spoken: options?.Spoken == true, conversation: options?.Conversation, answerWithin: options?.AnswerWithin,
                writeCost: options?.WriteCost)
            .ConfigureAwait(false);

        var fits = turn.Tools.Count > 0;
        if (!fits)
            CircleAI.Core.Logging.CircleLog.Info("Context",
                "tool turn: no tool can be read in this turn's time on this brain, so it is answered as a streamed turn; the tools stay on for a turn that fits");
        return fits;
    }

    /// <summary>What the model is told when its tool call could not be read: the template's own form, spelled out.</summary>
    /// <remarks>
    /// The Qwen3.5 template's XML form (ToolCallGrammar's), not JSON: it is what the model was
    /// trained to write, and what the C# engine holds a call to once it is opened.
    /// </remarks>
    internal const string MalformedToolCallReply =
        "{\"error\": \"The tool call could not be read. Write it again in exactly this form: "
        + "<tool_call>\\n<function=NAME>\\n<parameter=NAME>\\nVALUE\\n</parameter>\\n</function>\\n</tool_call>\"}";

    /// <summary>A tool call that could not be read, as Wolverine reads it (S6). Nothing of the reply travels.</summary>
    private CircleAI.Core.Logging.HealthEvent MalformedToolCall() =>
        CircleAI.Core.Logging.HealthEvents.Of("Tools", "tool call", "MalformedToolCall", "AIService.AgenticChatAsync",
            "a reply looked like a tool call and none of it could be read", subject: _resolvedModelId);

    // ------------------------------------------------------------------
    // v2.0 — Feedback
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task SubmitFeedbackAsync(FeedbackSignal signal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ThrowIfDisposed();

        if (_options.FeedbackStore is null) return;

        try
        {
            await _options.FeedbackStore.AddAsync(signal, ct).ConfigureAwait(false);

            // Update in-memory persona from the signal.
            var persona = await EnsurePersonaAsync(ct).ConfigureAwait(false);
            if (signal.Polarity == FeedbackPolarity.Positive)
                persona.PositiveSignals++;
            else if (signal.Polarity == FeedbackPolarity.Negative)
                persona.NegativeSignals++;
            persona.TotalInteractions++;

            // Gap 6 — run FeedbackAnalyser and apply persona adaptations.
            var recentSignals = await _options.FeedbackStore
                .GetRecentAsync(20, ct)
                .ConfigureAwait(false);

            var adaptation = new FeedbackAnalyser().Analyse(recentSignals);

            // Verbosity: float delta maps to string state machine.
            if (adaptation.VerbosityDelta < 0f)
                persona.Verbosity = persona.Verbosity switch
                {
                    "detailed" => "balanced",
                    _          => "brief",
                };
            else if (adaptation.VerbosityDelta > 0f)
                persona.Verbosity = persona.Verbosity switch
                {
                    "brief" => "balanced",
                    _       => "detailed",
                };

            // Formality: same pattern (analyser returns 0 currently; wired for future).
            if (adaptation.FormalityDelta < 0f)
                persona.Formality = persona.Formality switch
                {
                    "formal"  => "neutral",
                    _         => "casual",
                };
            else if (adaptation.FormalityDelta > 0f)
                persona.Formality = persona.Formality switch
                {
                    "casual" => "neutral",
                    _        => "formal",
                };

            // Accumulate preferred topic weights.
            foreach (var topic in adaptation.PreferredTopics)
            {
                persona.TopicWeights.TryGetValue(topic, out var existing);
                persona.TopicWeights[topic] = existing + 1f;
            }

            await TrySavePersonaAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to store feedback signal; non-fatal.");
        }
    }

    // ------------------------------------------------------------------
    // DisposeAsync
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _shutdownCts.Cancel(); } catch { /* already disposed */ }
        try { _pressureSub?.Dispose(); } catch { /* swallow */ } finally { _pressureSub = null; }

        // Persist persona before teardown.
        await TrySavePersonaAsync().ConfigureAwait(false);

        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); }
        catch { /* swallow */ }

        if (_slots is not null)
            try { await _slots.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
        _slots = null;

        if (_generator is IAsyncDisposable adisp)
            try { await adisp.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
        else
            try { _generator?.Dispose(); } catch { /* swallow */ }
        _generator = null;

        _shutdownCts.Dispose();
        _startGate.Dispose();
    }

    // ------------------------------------------------------------------
    // Private — startup helpers
    // ------------------------------------------------------------------

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        if (_started) return;
        await StartAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The registry's generation profile for a model, or null.</summary>
    /// <remarks>Never throws: an unreadable registry keeps the bundle's own sampler.</remarks>
    private CircleAI.Core.Models.GenerationProfile? ProfileFor(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        try
        {
            if (_modelRegistry is not null)
                return _modelRegistry.GetLatestModel(modelId!)?.Generation;

            using var registry = new CircleAI.Core.Models.ModelRegistryService();
            return registry.GetLatestModel(modelId!)?.Generation;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Whether the registry retires this model below the brain's floor.</summary>
    /// <remarks>Never throws: an unreadable registry retires nothing.</remarks>
    private bool IsRetired(string modelId)
    {
        try
        {
            if (_modelRegistry is not null)
                return _modelRegistry.GetLatestModel(modelId)?.Retired == true;

            using var registry = new CircleAI.Core.Models.ModelRegistryService();
            return registry.GetLatestModel(modelId)?.Retired == true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> ResolveModelPathAsync(CancellationToken ct)
    {
        // 1. Explicit path wins — used by tests and devs pinning a local file.
        if (!string.IsNullOrWhiteSpace(_options.ModelPath))
        {
            if (!System.IO.File.Exists(_options.ModelPath))
                throw new System.IO.FileNotFoundException(
                    "Configured AIOptions.ModelPath does not exist.",
                    _options.ModelPath);
            _resolvedModelId = _options.ModelId; // may be null; downstream tolerates
            return _options.ModelPath!;
        }

        if (_modelLoader is null)
            throw new InvalidOperationException(
                "AIService needs either AIOptions.ModelPath or an IModelLoader.");

        // 2. Resolve ModelId — pinned by consumer, or auto-selected from the
        //    live device when null. The directive's "infer from device, don't
        //    ask the consumer" principle: consumer states intent (capabilities
        //    via AIOptions, currently fixed to Default), SDK answers the model.
        var modelId      = _options.ModelId;
        var autoSelected = false;

        // NOT A RETIRED ONE, EVEN WHEN PINNED. "Nothing less than Qwen3.5 is the LLM"
        // holds on every route, and a pinned ModelId - the desktop head's
        // CIRCLEAI_MODEL, any DI host's AIOptions - is the route that walks around
        // the selector. It would also be downloaded here if missing.
        if (!string.IsNullOrWhiteSpace(modelId) && IsRetired(modelId!))
        {
            if (_modelSelector is null)
                throw new InvalidOperationException(
                    $"AIOptions.ModelId '{modelId}' is retired below the brain's floor " +
                    "(nothing less than Qwen3.5 is the LLM), and no IModelSelector is " +
                    "registered to choose instead.");

            _logger.LogWarning(
                "AIOptions.ModelId {ModelId} is retired below the brain's floor; choosing instead.", modelId);
            modelId = null;
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            if (_modelSelector is null)
                throw new InvalidOperationException(
                    "AIOptions.ModelId is null and no IModelSelector is registered. " +
                    "Either pin ModelId / ModelPath, or call AddCircleAI which wires " +
                    "DeviceAwareModelSelector by default.");

            var deviceCtx = _options.DeviceContext ?? DefaultDeviceContext.Instance;
            var probe     = deviceCtx is DefaultDeviceContext ddc
                ? ddc.BuildProbe()
                : DeviceProbe.Snapshot(); // generic context — probe from runtime
            // ASK THE MODALITY SELECTOR FIRST for anything that is not plain
            // text. BestFit only knows the chat catalogue, so a Vision request
            // it cannot satisfy comes back as a generic "no model satisfies
            // required capabilities" — true, but it does not distinguish "we
            // ship no VLM" from "this device is too small for the one we ship",
            // which are different problems with different fixes. PlanFor draws
            // that line and its Reason is written to be shown to a person.
            if (_options.RequiredCapabilities.HasFlag(ChatCapability.Vision))
            {
                var visionPlan = PlanFor(ModelModality.Vision, probe);
                if (!visionPlan.IsAvailable)
                    throw new InvalidOperationException(
                        $"Vision was requested but cannot be served: {visionPlan.Reason}. " +
                        "Catalogue a vision model, or drop ChatCapability.Vision from " +
                        "AIOptions.RequiredCapabilities.");
            }

            var selection = _modelSelector.BestFit(probe, _options.RequiredCapabilities);

            modelId             = selection.ModelId;
            _resolvedDeviceTier = selection.Tier;
            autoSelected        = true;
        }

        // A pinned model walks around the selector above, which is the only place
        // the device tier gets resolved - so _resolvedDeviceTier would stay at its
        // Desktop field default, and the context window and agentic budget would
        // size for a desktop. A watch that pins the 2B then loads a 32k context on
        // 1.8 GB of RAM and thrashes flash until the kernel kills it. Resolve the
        // tier from the probe whenever the selector did not run, so a pinned brain
        // still gets its own device's tier.
        if (!autoSelected)
            _resolvedDeviceTier = ProbeDevice().Classify();

        _resolvedModelId = modelId;
        _autoSelected    = autoSelected;
        await FireObserverAsync(
            o => o.OnModelFetchingAsync(modelId!, autoSelected, ct), ct)
            .ConfigureAwait(false);

        // 3. Already on disk? Use it.
        //
        // Ask the loader whether the model is COMPLETE — do not just test that
        // GetModelPath's file exists. For an MNN bundle that path is config.json:
        // 403 bytes, downloaded first, and present long before the 450 MB weight
        // file beside it. A download interrupted after those first few KB left a
        // directory that passed this gate forever, so the download was skipped on
        // every subsequent launch and MNN failed with "load failed" every time.
        // The model could never repair itself, and on the P30 Lite it never did:
        // chat was dead on that phone from the first interrupted fetch onward.
        //
        // ModelExists checks the weight file, which is the thing that actually
        // has to be there.
        var existing = _modelLoader.GetModelPath(modelId!);
        if (!string.IsNullOrEmpty(existing) && System.IO.File.Exists(existing) && Complete(modelId!))
            return existing;

        // THE BRAIN LOADS WHAT IS THERE; IT DOES NOT FETCH - when the host says so.
        // A download here ran inline, ungated, uncancellable and inside the load's
        // breadcrumb; the service owns downloads and wants to be told instead.
        if (_options.NeverFetch)
            throw new ModelNotInstalledException(modelId!,
                damaged: !string.IsNullOrEmpty(existing) && System.IO.File.Exists(existing));

        // 4. Fetch via the loader.
        ct.ThrowIfCancellationRequested();
        _logger.LogInformation("Butler downloading model {ModelId}", modelId);
        var downloaded = await _modelLoader.DownloadModelAsync(modelId!).ConfigureAwait(false);
        if (string.IsNullOrEmpty(downloaded) || !System.IO.File.Exists(downloaded))
            throw new InvalidOperationException(
                $"Model loader returned an invalid path for '{modelId}'.");
        return downloaded;
    }

    /// <inheritdoc/>
    public async Task PrewarmAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!_started) { await StartAsync(ct).ConfigureAwait(false); return; }
        await WarmUpAsync(ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    // RT-02 — Session persistence (generalist floor only)
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<bool> SaveSessionAsync(string path, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(path)) return false;
        var generator = _generator;                 // always-warm generalist floor
        if (generator is null) return false;
        try { return await generator.SaveSessionAsync(path, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogDebug(ex, "Session save failed; non-fatal."); return false; }
    }

    /// <inheritdoc />
    public async Task<bool> LoadSessionAsync(string path, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(path)) return false;
        await EnsureStartedAsync(ct).ConfigureAwait(false);
        var generator = _generator;
        if (generator is null) return false;
        try { return await generator.LoadSessionAsync(path, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogDebug(ex, "Session load failed; non-fatal."); return false; }
    }

    // ------------------------------------------------------------------
    // Neuron — two-slot residency helpers
    // ------------------------------------------------------------------

    private DeviceProbe ProbeDevice()
    {
        var deviceCtx = _options.DeviceContext ?? DefaultDeviceContext.Instance;
        return deviceCtx is DefaultDeviceContext ddc ? ddc.BuildProbe() : DeviceProbe.Snapshot();
    }

    private static long EstimateModelBytes(string modelPath)
    {
        try { return new System.IO.FileInfo(modelPath).Length; }
        catch { return 0L; }
    }

    /// <summary>
    /// Build a fresh generator for a specific model id via the loader + factory.
    /// Shared by the RT-04 brownout swap and the Neuron specialist slot.
    /// </summary>
    /// <remarks>
    /// The capability-less overload keeps the brownout swap's call site, which
    /// re-builds the GENERALIST and so is text by definition.
    /// </remarks>
    private Task<IChatGenerator> BuildGeneratorAsync(string modelId, CancellationToken ct)
        => BuildGeneratorAsync(modelId, ChatCapability.None, ct);

    /// <summary>
    /// Build a generator suited to what the model was CHOSEN FOR.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>THIS IS WHY SEEING DID NOT SEE.</b> The specialist slot called the
    /// overload above, which builds a <see cref="QwenTextGenerator"/> for
    /// whatever id it is handed - and <c>QwenTextGenerator</c> does not contain
    /// the string <c>ImageBytes</c> anywhere. So a vision model was loaded into
    /// a text generator and the picture was discarded without a word.
    /// </para>
    /// <para>
    /// Everything ahead of this point was already right, which is what made it
    /// hard to see: on a P30 the concierge routed to the vision specialist, the
    /// selector best-fit SmolVLM-256M, the bundle downloaded, the bitmap was
    /// decoded and scaled to 478x1024, and the bytes rode a ChatMessage intact
    /// all the way down. The model then answered "I am not actually able to
    /// access external images" - and it was telling the truth.
    /// </para>
    /// <para>
    /// <c>KimiVlGenerator</c> is the vision-capable one and it was complete the
    /// whole time; it was simply only ever constructed on the DI path in
    /// <c>ServiceCollectionExtensions</c>, which the native Android head does
    /// not use. The branch below is the same test that path already makes, so
    /// the two now agree instead of disagreeing silently.
    /// </para>
    /// </remarks>
    private async Task<IChatGenerator> BuildGeneratorAsync(
        string modelId, ChatCapability capability, CancellationToken ct)
    {
        if (_modelLoader is null)
            throw new InvalidOperationException(
                $"Building model '{modelId}' by id requires an IModelLoader.");

        // Completeness, not mere presence — see ResolveModelPathAsync. Testing
        // only that GetModelPath's file exists accepts a bundle whose config.json
        // arrived and whose weights did not.
        var existing = _modelLoader.GetModelPath(modelId);
        var present = !string.IsNullOrEmpty(existing) && System.IO.File.Exists(existing) && Complete(modelId);
        if (!present && _options.NeverFetch)
            throw new ModelNotInstalledException(modelId,
                damaged: !string.IsNullOrEmpty(existing) && System.IO.File.Exists(existing));
        var modelPath = present
            ? existing
            : await _modelLoader.DownloadModelAsync(modelId).ConfigureAwait(false);
        if (string.IsNullOrEmpty(modelPath) || !System.IO.File.Exists(modelPath))
            throw new InvalidOperationException($"Model '{modelId}' resolution failed.");

        var contextSize = Shared(_options.ContextSize
            ?? DeviceTierDefaults.ContextWindow(_resolvedDeviceTier));

        // A HOST-SUPPLIED FACTORY STILL WINS. Overriding it here would take a
        // decision away from a host that made one deliberately.
        if (_generatorFactory is not null)
        {
            Console.WriteLine($"CIRCLEAI-SLOT built=host-factory model={modelId} cap={capability}");
            return _generatorFactory(modelPath);
        }

        return BuildByEngine(modelId, modelPath, contextSize, capability);
    }

    // THE BALANCE'S SHARE OF THE CONTEXT (Step 4): all of it unless the device is under pressure,
    // and never so little that a persona and a question no longer fit.
    private int Shared(int contextSize)
    {
        var share = _options.ContextShare;
        if (share is >= 1 or <= 0 || double.IsNaN(share)) return contextSize;
        return Math.Max(Math.Min(512, contextSize), (int)(contextSize * share));
    }

    /// <summary>The generator that can actually OPEN this model, chosen by its engine.</summary>
    /// <remarks>
    /// <c>new LlamaGenerator</c> APPEARED NOWHERE IN THIS REPOSITORY. A grep for it over
    /// every .cs file returned nothing, and this method is why: the llama.cpp bridge was
    /// built, its natives staged for win-x86, win-x64 and android-arm64,
    /// LlamaQuantSupport could tell a prism fork from stock, the assessor could mark a
    /// GGUF row compatible and the selector could choose one - and then the .gguf was
    /// handed to QwenTextGenerator, which is MNN. Every GGUF brain in the registry was
    /// unreachable at the last step. That is the defect this repo's README calls its
    /// commonest by a wide margin, and a grep for callers was again worth more than a
    /// green test run.
    /// <para>
    /// <see cref="EngineChoice.Run"/> IS the question "open this one with what", and this
    /// is the caller its own header names - "the loader asks 'open this one with what' -
    /// Run". It had no caller either.
    /// </para>
    /// </remarks>
    // Tells the host which part of the start is running; a host's handler never stops a start.
    private void Step(CircleAI.Assistant.Lifecycle.LoadStep step)
    {
        try { _options.LoadStepChanged?.Invoke(step); }
        catch (Exception ex) { _logger.LogDebug(ex, "LoadStepChanged threw; the start goes on."); }
    }

    // Tells the host which brain answers the turn (OPEN-GAPS E33); a host's handler never stops a turn.
    private void TellAnswering(CircleAI.Assistant.Requests.AnsweringBrain brain)
    {
        try { _options.Answering?.Invoke(brain); }
        catch (Exception ex) { _logger.LogDebug(ex, "Answering threw; the turn goes on."); }
    }

    // internal, not private: the seam test builds through it directly.
    internal IChatGenerator BuildByEngine(
        string? modelId, string modelPath, int contextSize, ChatCapability capability)
        // THE ONE BRAIN FACTORY (S4). This method WAS the engine choice, reached by three of the
        // six sites that build a brain; the body moved to BrainFactory so the other three -
        // AddCircleAI, the in-process session, the inference server - ask the same question.
        // The persona and the sampler still reach MNN at load, the only moment it reads them.
        => BrainFactory.Default.Build(new BrainRequest(modelPath)
        {
            ModelId = modelId,
            Entry = modelId is { Length: > 0 } ? _modelRegistry?.GetLatestModel(modelId) : null,
            Engine = _options.Engine,
            ContextSize = contextSize,
            Threads = _options.ThreadCount,
            KvMode = _options.KvMode,
            Capability = capability,
            SystemPrompt = _options.SystemPrompt,
            SamplerJson = ProfileFor(modelId)?.SamplerConfigJson(),
        });

    /// <summary>Whether a model's files are complete enough to load.</summary>
    /// <remarks>
    /// THE HASH IS PAID ONCE, NOT ON EVERY START. ModelExists SHA-256s the whole weight
    /// file - about 9.4 s on the P30, on every cold start. A host that verified the
    /// files when they arrived (and checks that they have not changed since) sets
    /// SkipLoadHash, and the load trusts the size check instead.
    /// </remarks>
    private bool Complete(string modelId) =>
        _options.SkipLoadHash && _modelLoader is BundleModelLoader bundles
            ? bundles.ModelPresent(modelId)
            : _modelLoader!.ModelExists(modelId);

    /// <summary>
    /// Neuron slot selection. With no router configured this returns the
    /// generalist (identical to the single-slot path). With a router: it
    /// classifies the turn and, on a specialist decision, best-fits + hot-loads
    /// (admission-gated) a specialist into the second slot and answers from it.
    /// Any miss — no selector/loader, a best-fit that resolves to the generalist
    /// itself, gate denial, or a build failure — degrades to the generalist and
    /// never throws.
    /// </summary>
    /// <remarks>
    /// AND IT SAYS WHICH BRAIN ANSWERS (<see cref="AIOptions.Answering"/>, OPEN-GAPS E33): a
    /// specialist as it is brought in, before its load - a second brain loading beside the first is
    /// where a phone runs out of memory - and the main brain whenever it is the one answering, so a
    /// specialist that was denied is not left named.
    /// </remarks>
    private async Task<IChatGenerator> SelectSlotAsync(
        string userQuery, bool hasImage, CancellationToken ct)
    {
        var generator = await ChooseSlotAsync(userQuery, hasImage, ct).ConfigureAwait(false);
        if (!(_slots is { } slots && ReferenceEquals(generator, slots.ResidentSpecialist)) && _resolvedModelId is { } main)
            TellAnswering(new CircleAI.Assistant.Requests.AnsweringBrain(main, CircleAI.Assistant.Requests.AnsweringBrain.Main));
        return generator;
    }

    // The choice itself; SelectSlotAsync says which brain it came to.
    private async Task<IChatGenerator> ChooseSlotAsync(
        string userQuery, bool hasImage, CancellationToken ct)
    {
        var generalist = _generator
            ?? throw new InvalidOperationException("Butler is not ready.");

        var router = _options.Router;
        if (router is null)
        {
            Console.WriteLine("CIRCLEAI-SLOT generalist: no router configured");
            return generalist;
        }

        Neuron.RouteDecision decision;
        try { decision = router.Route(new Neuron.RouteContext(userQuery ?? string.Empty, hasImage)); }
        catch { return generalist; }   // a router fault must never break generation

        if (decision.Organ != Neuron.Organ.Specialist)
        {
            Console.WriteLine($"CIRCLEAI-SLOT generalist: router chose {decision.Organ}");
            return generalist;
        }

        // Specialists need a selector (to best-fit the capability) and a loader
        // (to fetch/build the bundle). Absent either, the generalist answers.
        if (_modelSelector is null || _modelLoader is null)
        {
            Console.WriteLine(
                $"CIRCLEAI-SLOT generalist: selector={_modelSelector is not null} " +
                $"loader={_modelLoader is not null} - a specialist needs both");
            return generalist;
        }

        try
        {
            var selection = _modelSelector.BestFit(ProbeDevice(), decision.Capability);

            // Best-fit resolved to the generalist itself — no second slot needed.
            if (string.Equals(selection.ModelId, _resolvedModelId, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(
                    $"CIRCLEAI-SLOT generalist: best-fit for {decision.Capability} IS the generalist " +
                    $"({selection.ModelId})");
                return generalist;
            }

            _slots ??= new Neuron.ResidentSlotManager(_generalistReservedBytes, ProbeDevice);
            TellAnswering(new CircleAI.Assistant.Requests.AnsweringBrain(selection.ModelId, $"{decision.Capability} specialist"));
            // THE CAPABILITY WAS KNOWN HERE AND THROWN AWAY ONE LINE LATER. The
            // slot manager's callback takes only an id, so passing the method
            // group dropped decision.Capability at exactly the point that
            // decides which generator gets built.
            var admission = await _slots.EnsureSpecialistAsync(
                    selection,
                    (id, token) => BuildGeneratorAsync(id, decision.Capability, token),
                    ct)
                .ConfigureAwait(false);

            // Denied / failed → generalist; admitted / already-resident → specialist.
            // AND IT SAYS WHICH, because both outcomes looked identical from
            // outside: a denied admission answers perfectly well, in text, about
            // a picture it never got.
            Console.WriteLine(
                $"CIRCLEAI-SLOT admission={(admission.Generator is not null ? "granted" : "DENIED")} " +
                $"cap={decision.Capability} model={selection.ModelId}");
            return admission.Generator ?? generalist;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // THIS SWALLOWED THE REASON. A specialist that throws on load is
            // indistinguishable from one that was never asked for.
            Console.WriteLine($"CIRCLEAI-SLOT generalist: {ex.GetType().Name}: {ex.Message}");
            return generalist;
        }
    }

    /// <summary>What is said, in place of an answer, about a picture the brain answering cannot see.</summary>
    public const string CannotSeeIt =
        "I can't see pictures with the brain running here, so I won't guess what's in this one.";

    // A PICTURE HANDED TO A BRAIN THAT CANNOT SEE IS REFUSED IN WORDS, NEVER ANSWERED (S9). The MNN
    // text generator never reads a picture, so on the P30 on 2026-11-02 a question about a photo
    // through the app's own path came back as a confident sentence about a picture the brain never
    // got. A vision specialist answers when the router brings one in (SightRouter); when none is
    // admitted, or nothing routes, the person is told rather than guessed at.
    private static bool Blind(IChatGenerator generator, bool hasImage)
    {
        if (!hasImage || generator is ISeeingGenerator { CanSee: true }) return false;
        Console.WriteLine($"CIRCLEAI-SLOT a picture reached {generator.GetType().Name}, which cannot see it: refused, not answered");
        return true;
    }

    /// <summary>
    /// Exercises the native path once so the first real call does not.
    /// </summary>
    /// <remarks>
    /// WARMS THE PROMPT A REAL TURN WILL SEND, not the bare one. The point is
    /// to leave a prefix-cache snapshot under the key the first question will
    /// look up; warming a system prompt nothing ever sends writes a snapshot
    /// nothing ever finds.
    /// <para>
    /// THIS WAS TRIED BEFORE AND RECORDED AS WORSE, so here is why that verdict
    /// no longer holds. The measurement was:
    /// </para>
    /// <code>
    ///                    warm-up                    first question
    ///   bare      prompt= 66 tok, prefill  2 455 ms   prompt=102 tok, 3 329 ms
    ///   enriched  prompt=495 tok, prefill 13 239 ms   prompt=102 tok, 3 658 ms
    ///   model load 16.4 s -> 22.9 s
    /// </code>
    /// <para>
    /// Two things have changed since. The 495 tokens were mostly the TOOL BLOCK,
    /// which at the time was assembled for any turn; it is now latched off until
    /// something asks for a tool, and the phone's own log confirms a real voice
    /// turn carries none of it — <c>enrichment=131 tools=0</c>, about 35 tokens
    /// rather than 400. And the first turn was "unchanged" because the mechanism
    /// that would have carried the warm-up forward was switched off:
    /// <c>UsePrefixCache</c> defaults to false and nothing in the tree set it,
    /// so there was no cache to hit and nothing to be gained by matching a key.
    /// </para>
    /// <para>
    /// Both are now true, so the old note's own closing sentence applies —
    /// making the first turn fast needs the prefix cache to survive across
    /// process starts. That is this, plus <c>UsePrefixCache</c> at the caller.
    /// </para>
    /// <para>
    /// AN EMPTY QUERY, DELIBERATELY. Enrichment adds retrieved memories and
    /// skill descriptions only when there is a question to retrieve against, so
    /// an empty one yields exactly the stable part — persona and device context
    /// — which is the part every turn shares and the only part worth caching.
    /// </para>
    /// </remarks>
    private async Task WarmUpAsync(CancellationToken ct)
    {
        var generator = _generator;
        if (generator is null) return;

        var seed = new[]
        {
            new ChatMessage("system", _options.SystemPrompt),
            new ChatMessage("user", "."),
        };

        // Built the same way a real turn's messages are, so the system message —
        // and therefore the prefix-cache key derived from it — is the same one
        // the first question will ask for. FOR THIS GENERATOR, so a brain that takes
        // its tools in its template warms the system turn real turns will send.
        var warm = await PrepareTurnAsync(seed, string.Empty, plain: false, generator, ct).ConfigureAwait(false);

        var warmOptions = warm.With(new GenerationOptions
        {
            MaxTokens = 1,
            Temperature = 0f,
            // The whole reason this runs before anybody asks anything: the
            // prefill of the shared system block is written to disk here, where
            // no one is waiting for it, instead of in front of the first
            // question, where they are.
            UsePrefixCache = true,
        });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        _ = await generator.GenerateAsync(warm.Messages, warmOptions, linked.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Has a brain that takes its tools in its template read them once, where nobody is waiting: the
    /// persona and every tool, as a tool turn sends them.
    /// </summary>
    /// <remarks>
    /// NOT IN THE WARM-UP, AND NOT THROUGH A TURN. On the P30 on 2026-11-05 a turn with the phone's three
    /// tools held 633 tokens to read and two minutes to read them at 460 ms each, so "Use the calculator:
    /// what is 6789 times 3?" stopped at the deadline, and because it stopped before the system turn ended
    /// no primed start formed for the next one either. Four minutes in a warm-up would hold the brain back
    /// from answering anything. So this runs after the service is ready, in the gaps between turns, and
    /// once per install: what it keeps is on disk for every later start, and one it left unfinished is
    /// gone on with.
    /// <para>
    /// The order is <see cref="AvailableToolsAsync"/>'s, the one a tool turn offers them in: the block
    /// is the same tokens or it is another block.
    /// </para>
    /// </remarks>
    private async Task PrimeToolsAsync(IReadingGenerator reader)
    {
        try
        {
            var stop = _shutdownCts.Token;
            var tools = (await AvailableToolsAsync(stop).ConfigureAwait(false)).Where(t => t is not null).ToList();
            if (tools.Count == 0 || string.IsNullOrWhiteSpace(_options.SystemPrompt)) return;
            if (!HasRoomToPrime())
            {
                CircleAI.Core.Logging.CircleLog.Info("Context", "the tools are left unread for now: the device is short of memory, hot or nearly flat");
                return;
            }

            ChatMessage[] seed = [new("system", _options.SystemPrompt), new("user", ".")];
            await reader.PrimeAsync(seed, tools, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The brain was let go. What was read is on disk, and its next start goes on from there.
        }
        catch (Exception ex)
        {
            // Nobody is waiting on this: a tool turn reads the block itself, as it did before.
            _logger.LogWarning(ex, "Butler could not read the tools ahead of a turn.");
        }
    }

    /// <summary>Whether the device has room for work nobody is waiting on: memory, heat and battery.</summary>
    private bool HasRoomToPrime()
    {
        if (_pressureSource?.Current is > MemoryPressureLevel.Normal) return false;
        try
        {
            return PowerBudgetPolicy.Conditions?.Invoke() is not { } now || (!now.Hot && now.BatteryPercent is not < 15);
        }
        catch
        {
            return true;   // a reading that fails knows nothing, as PowerBudgetPolicy has it
        }
    }

    // ------------------------------------------------------------------
    // Private — v2.0 context enrichment
    // ------------------------------------------------------------------

    /// <summary>
    /// Builds the enriched message list:
    ///   1. Augmented system prompt (persona hints + device context + RAG snippets)
    ///   2. Original conversation messages
    /// </summary>
    // internal, not private: AssemblyInfo already grants CircleAI.Tests access
    // (same reason ParseToolCall is internal). Prompt composition decides what
    // the model can actually know, so it is worth asserting directly rather
    // than inferring from a generated reply.
    /// <param name="forceTools">
    /// Always include the tool block, whatever the question looks like.
    /// </param>
    /// <remarks>
    /// Set by the agentic path, which exists FOR tool use — a caller that has
    /// explicitly asked to run the tool loop has already answered the question
    /// the cue test is guessing at, and letting the guess overrule them would
    /// disarm the loop on any turn whose wording happened not to match.
    /// </remarks>
    internal async Task<List<ChatMessage>> PrepareMessagesAsync(
        IReadOnlyList<ChatMessage> messages,
        string userQuery,
        CancellationToken ct,
        bool forceTools = false,
        string? retrievalQuery = null,
        TurnTimingRecorder? timing = null)
        => (await PrepareTurnAsync(messages, userQuery, plain: false, generator: null, ct, forceTools, retrievalQuery, timing)
            .ConfigureAwait(false)).Messages;

    /// <summary>A turn's messages, and the tools to hand a generator that takes them in its own template.</summary>
    /// <param name="Messages">The turn as it will be read.</param>
    /// <param name="Tools">The tools offered in the generator's own template.</param>
    /// <param name="Notes">
    /// What the last user message is made of when notes were put in front of the question - so Fit can cut them to
    /// their ceiling and leave the question whole; null when it carries none.
    /// </param>
    /// <param name="MaxTokens">The most the answer may write in the time left, as Fit worked it out; null to leave the call's.</param>
    /// <param name="ToRead">The tokens the turn reads, by the brain's own count, when Fit measured it; null when it did not.</param>
    private readonly record struct PreparedTurn(List<ChatMessage> Messages, IReadOnlyList<ToolDefinition> Tools,
        TurnNotes? Notes = null, int? MaxTokens = null, int? ToRead = null)
    {
        /// <summary>
        /// The call's options, offering this turn's tools when there are any to hand over, and writing no more than the
        /// time left holds (<see cref="Fit"/>) when that is less than the call allowed.
        /// </summary>
        public GenerationOptions With(GenerationOptions options)
        {
            var with = Tools.Count > 0 ? options.WithTools(Tools) : options;
            return MaxTokens is { } most && with.MaxTokens > 0 && most < with.MaxTokens ? with.WithMaxTokens(most) : with;
        }
    }

    /// <summary>
    /// <see cref="PrepareMessagesAsync"/> for a turn about to go to <paramref name="generator"/>:
    /// the tools go to a generator that takes them in its own template (<see cref="IToolCallingGenerator"/>)
    /// as the tools themselves, and to any other as a note, as before.
    /// </summary>
    /// <remarks>
    /// A PLAIN CALL REACHES THE MODEL AS IT CAME (<see cref="GenerationOptions.Plain"/>): no persona,
    /// no notes, no tools. The translation engine writes its own whole prompt, and notes put in
    /// front of it were translated along with the sentence, or got the sentence answered.
    /// </remarks>
    /// <summary>How long a spoken question has to be for the brain's reading of it to be worth more than a note.</summary>
    private const int ReadAsSaidFrom = 100;

    /// <summary>Whether the brain has read this question as it was said, so nothing can go in front of it.</summary>
    /// <remarks>
    /// A NOTE GOES AT THE HEAD OF THE TURN, AND SENDS THE BRAIN BACK TO THERE. On the P30 on 2026-11-08 a skill
    /// picked by the words of half a minute of talking cost 12 s of reading it had already done, on an answer
    /// the ears had finished a second after the last word. And half a minute has a word for every skill there is.
    /// </remarks>
    internal static bool ReadAsItWasSaid(string? question, bool spoken) => spoken && question?.Length > ReadAsSaidFrom;

    private async Task<PreparedTurn> PrepareTurnAsync(
        IReadOnlyList<ChatMessage> messages,
        string userQuery,
        bool plain,
        IChatGenerator? generator,
        CancellationToken ct,
        bool forceTools = false,
        string? retrievalQuery = null,
        TurnTimingRecorder? timing = null,
        TimeSpan? readWithin = null,
        bool justRead = false,
        bool spoken = false,
        string? conversation = null,
        TimeSpan? answerWithin = null,
        TimeSpan? writeCost = null)
    {
        if (plain) return new PreparedTurn(messages.ToList(), System.Array.Empty<ToolDefinition>());
        timing?.Began("preparing");

        var toolsByTemplate = generator is IToolCallingGenerator;
        var enrichStarted = TurnTimingRecorder.Now();

        // Enrichment is computed ONCE and used differently depending on whether
        // the caller owns the system turn.
        //
        // A TOOL TURN ON A BRAIN WITH ITS TOOLS IN ITS TEMPLATE CARRIES NO SKILL NOTE. The tools already
        // say what it can do, and a skill is picked by the question's words: on the P30 on 2026-11-05
        // "Use the calculator: what is 6789 times 3?" carried 575 characters on using the clinic, 154
        // tokens, which is 70 s of the turn's 120 and the difference between an answer and none.
        var sources = new int[NoteSources.Length];
        //
        // AND NOTHING PICKED BY THE WORDS WHILE THE WORDS ARE COMING IN. On the P30 on 2026-11-06 "Write one
        // short" drew a note the whole question did not, and the brain read 158 tokens of it for 17 s with
        // the person waiting; a tool cue would have been hundreds.
        var noNotes = justRead || ReadAsItWasSaid(userQuery, spoken);
        var foundAt = new int[1];
        var enrichment = await BuildEnrichmentAsync(userQuery, ct, retrievalQuery, sources,
            skills: !noNotes && !(forceTools && toolsByTemplate), pastExchanges: !noNotes, spoken: spoken, foundAt: foundAt).ConfigureAwait(false);

        // WHICH NOTES RIDE THIS TURN, BY SOURCE AND LENGTH - NEVER THEIR WORDS, which are the
        // person's. On the P30 on 2026-11-04 a 35-character question carried 210 characters of
        // notes, about half of the 43 s the phone took to read its prompt, and CIRCLEAI-PROMPT
        // below could say only how many there were, not where they came from.
        CircleAI.Core.Logging.CircleLog.Info("Context", NotesLine(enrichment.Length, sources));

        // Tool descriptions are a CAPABILITY CONTRACT. If a ToolBridge is
        // registered and the model is never told the tools exist, tool calling
        // silently no-ops and looks like a model failure — so this is appended
        // regardless of who owns the system turn.
        //
        // BUT NOT ON EVERY TURN, because the contract is not free. Measured on a
        // P30 Lite with Qwen2.5-1.5B: the block took the prompt from 33 tokens to
        // 449, and prefill on that phone costs ~70 ms per prompt token — so
        // first-token time went from 4.5 s to 27.5 s. Twenty-three seconds of
        // JSON schemas, prefilled again on every question, to answer "I am
        // feeling lonely today."
        //
        // Sent only when the turn might actually reach for a tool. Getting this
        // wrong in one direction costs a tool call the model could have made;
        // getting it wrong in the other costs every user twenty-three seconds of
        // silence on every question. The asymmetry is not close.
        // ONCE ON, IT STAYS ON — and that is a latency fix, not a capability one.
        //
        // The gate above is per-QUESTION and the block it controls sits in the
        // per-CONVERSATION system message. So the system message flipped between
        // turns, and because it is the first thing in the prompt, every flip
        // invalidated the KV prefix for the WHOLE conversation.
        //
        // Caught on the P30 by the bench, four questions in:
        //
        //     "What is 17 times 4?"                -> prompt=30 tok,   prefill  1 028 ms
        //     "How many days are in a leap year?"  -> prompt=1081 tok, prefill 36 161 ms
        //
        // Nothing was slow. "how many" is a tool cue and "17 times 4" is not, so
        // the block arrived, the system message changed, and the entire
        // conversation was prefilled again from the top. Thirty-six seconds
        // before the first word.
        //
        // The note below rightly says stable things belong in the system message.
        // The tool block was the one thing in there that was not stable.
        //
        // Latching makes it stable again. The 449-token cost measured earlier is
        // only paid REPEATEDLY when the cache misses; held constant, it is
        // prefilled once for the conversation and every later turn reuses it. So
        // the first tool-ish question pays for the block once, and after that it
        // is free — instead of every question after it paying a full re-prefill.
        //
        // Still off until something actually asks for it, so the FIRST turn of a
        // conversation stays cheap. That first impression is the one that matters.
        // ONLY THE TOOLS THE QUESTION CAN USE, AND THE SET ONLY GROWS.
        //
        // Sending the whole catalogue on any cue was measured at 1 235
        // characters — about 300 tokens, ten seconds of prefill — including
        // tools with no bearing on the question. "How many days in a leap year"
        // was carrying a battery reader and a product price lookup.
        //
        // The set ACCUMULATES rather than being recomputed per turn, for the
        // same reason the block latches at all: it lives in the system message,
        // which is the conversation's prefix, and a prefix that changes costs a
        // full re-prefill. A set that shrank when the subject changed would
        // invalidate the cache on every topic switch — the exact bug latching
        // was introduced to fix. Growing only when a genuinely new capability is
        // needed costs one re-prefill per new capability, and nothing after.
        //
        // NONE OF THAT ON A BRAIN THAT KEEPS ITS SYSTEM TURNS ON DISK. Changing the
        // system turn costs it a file, not a re-read: the persona and the persona
        // with its tools are each a start of their own, and a turn begins after
        // whichever it opens with. Latched, one tool turn left the block in front of
        // every question after it - on the P30 on 2026-11-05 a token went from about
        // 560 ms to about 800 ms and a reply from 1.51 to 1.15 tokens a second, for
        // the rest of the process. So it is offered what each turn asks for.
        var named = generator is IReadingGenerator ? new HashSet<string>(StringComparer.Ordinal) : _latchedTools;

        // NOT ON A SPOKEN TURN, WHICH HAS NOTHING TO RUN THEM WITH. A tool cue is words in a question, and
        // on the P30 on 2026-11-07 "How many people live in South Africa?" put every tool in front of the
        // brain: 782 tokens, 17,9 s of silence, and the answer was the call itself, nobody there to make it.
        var all = !justRead && (forceTools || !spoken && (_toolsLatched || NeedsTools(userQuery)))
            ? await AvailableToolsAsync(ct).ConfigureAwait(false)
            : System.Array.Empty<ToolDefinition>();

        if (all.Count > 0)
        {
            // NULL-GUARDED, AND THE LINE BELOW ALREADY WAS. RelevantTools skips
            // nulls on its way through, so the guess path was safe - but
            // forceTools hands `all` straight back, and AvailableToolsAsync only
            // guards the LIST being null, never its elements. A bridge that
            // yields one null entry then threw here, before the prompt was even
            // assembled, and a person saw "Object reference not set to an
            // instance of an object" in the chat. Measured on a P30 on
            // 2026-09-13: every question carrying a tool cue - "weather" among
            // them - died on this line.
            // THE TOOL LOOP OFFERS EVERY TOOL: the block it reads is the one read ahead in the gaps (PrimeToolsAsync),
            // and any part of it is a block of its own, read from nothing. Whether a tool turn can afford that block
            // at all is asked before the loop runs (ToolsFitAsync, 2026-12-12) - not decided by offering less of it.
            var wanted = forceTools ? all : RelevantTools(all, userQuery);
            foreach (var t in wanted)
                if (t is not null) named.Add(t.Name);
        }

        if (_latchedTools.Count > 0) _toolsLatched = true;

        IReadOnlyList<ToolDefinition> offered = named.Count == 0
            ? System.Array.Empty<ToolDefinition>()
            : all.Where(t => t is not null && named.Contains(t.Name)).ToList();

        // THE MODEL'S OWN TOOLS BLOCK, NOT OUR NOTE, FOR A GENERATOR THAT TAKES ONE. Qwen3.5 was
        // trained on its template's tools block and writes its call in that template's XML form;
        // the note below asks for JSON. The tools travel on the call instead, the template puts
        // them where the model learned to find them, and the note stays out of the prompt.
        var toolBlock = toolsByTemplate || offered.Count == 0
            ? string.Empty
            : ToolPromptRenderer.Render(offered);

        var hasSystem = messages.Any(m =>
            string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));

        // THE SYSTEM TURN IS THE PERSONA AND NOTHING ELSE; THE NOTES RIDE WITH THE QUESTION.
        //
        // This used to argue that grounding belongs in the system message so a KV
        // prefix survives between turns. That served string continuation, which no
        // longer happens: MNN owns the chat template, holds the persona as its own
        // system prompt from load, and every turn is a fresh templated conversation
        // (QwenTextGenerator). What IS true now is that a system message that changes
        // per turn cannot be MNN's system prompt at all - so per-turn notes (skills,
        // memory, device context, tools) go at the head of the LAST user message, in a
        // fixed delimited form, and the system turn stays byte-identical. On the P30
        // the 0.8B once answered the memory heading itself (E11); the delimiter and
        // the instruction not to repeat it are what that cost.
        var extra = (hasSystem && _options.SystemPromptEnrichment != SystemPromptEnrichment.Always)
            ? toolBlock
            : Combine(enrichment, toolBlock);

        // WHAT THE PROMPT IS ACTUALLY MADE OF. Added after a warm-up experiment
        // measured 495 prompt tokens where a real turn sends 102, with no
        // explanation that survived reading the code — enrichment defaults to
        // Always for both paths, and neither was asking for tools. Guessing at
        // prompt size from source has now been wrong twice; this prints it.
        // Console, not the logger: hosts wire a logger provider or they do not,
        // and this sample does not — the LogInformation version of this line
        // printed nowhere and cost a build to discover.
        Console.WriteLine(
            $"CIRCLEAI-PROMPT caller={_options.SystemPrompt?.Length ?? 0} " +
            $"enrichment={enrichment?.Length ?? 0} tools={toolBlock.Length} " +
            (toolsByTemplate ? $"templateTools={offered.Count} " : string.Empty) +
            $"query={userQuery?.Length ?? 0} hasSystem={hasSystem}");

        var prepared = new List<ChatMessage>(messages.Count + 1);
        if (!hasSystem && !string.IsNullOrWhiteSpace(_options.SystemPrompt))
            prepared.Add(new ChatMessage("system", _options.SystemPrompt));

        var lastUser = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
            if (string.Equals(messages[i].Role, "user", StringComparison.OrdinalIgnoreCase)) { lastUser = i; break; }

        // WHAT THE LAST MESSAGE IS MADE OF TRAVELS WITH THE TURN (2026-12-12), so Fit can cut its notes to their
        // ceiling and leave the question whole. A tool note for a generator without template tools is not a note
        // about the question, so it is never cut with them.
        TurnNotes? notes = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (i == lastUser && !string.IsNullOrWhiteSpace(extra))
            {
                prepared.Add(new ChatMessage("user", WithNotes(extra, m.Content)) { ImageBytes = m.ImageBytes });
                if (!string.IsNullOrWhiteSpace(enrichment) && !string.Equals(extra, toolBlock, StringComparison.Ordinal))
                    notes = new TurnNotes(enrichment, toolBlock, m.Content ?? string.Empty, foundAt[0]);
            }
            else
                prepared.Add(m);
        }

        if (timing is not null) timing.EnrichMs = TurnTimingRecorder.Since(enrichStarted);

        // THE KEY THE PREFIX CACHE WILL ACTUALLY USE. Two turns that agree on
        // this share a cached prefill; two that differ by one character do not,
        // and pay the difference in seconds. Printed so a miss can be explained
        // instead of guessed at — a warm-up and a first question that disagree
        // here is precisely the bug that made warming the model pointless.
        Console.WriteLine(
            "CIRCLEAI-SYSTEM " + Fingerprint(
                prepared.FirstOrDefault(m =>
                    string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))?.Content));

        return Fit(new PreparedTurn(prepared, toolsByTemplate ? offered : System.Array.Empty<ToolDefinition>(), notes),
            all.Where(t => t is not null).ToList(), generator, readWithin, conversation, answerWithin, writeCost);
    }

    /// <summary>
    /// The turn as far as <paramref name="generator"/> can read it in <paramref name="within"/>, by its
    /// own measure: the tools go first if they cost anything, then the history, oldest first. The tool
    /// loop gives no time: it asked for its tools, and it carries no history.
    /// </summary>
    /// <remarks>
    /// A TURN THAT CANNOT BE READ IN TIME IS NO ANSWER AT ALL. On the P30 on 2026-11-05 the C# 2B took
    /// about 450 ms a token and the session's history alone was about 170 s of reading, so five minutes
    /// of questions ended at the queue's two-minute deadline with nothing said - "Say hello in one word."
    /// among them. The history limit in characters was sized for MNN, 15 times faster.
    /// <para>
    /// THE TOKENS STILL TO READ, NOT THE TOKENS THERE ARE. What the brain already holds costs nothing,
    /// so a live conversation keeps its history and only a cold one is cut. A cut that leaves the prompt
    /// starting where the brain's state does is the cheapest of all, which is why this asks again after
    /// every exchange it takes out rather than working out one length: the next turn finds its place in
    /// the state that way.
    /// </para>
    /// <para>
    /// NOT THE NOTES: they are what was found for this question, and the cost of reading them is what
    /// the rest of the turn's time is for. NOT THE QUESTION: what cannot be cut is read, however long it
    /// takes, and the deadline is what stops it.
    /// </para>
    /// <para>
    /// THE TOOLS GO FIRST. A tool cue brings the template's tools block, hundreds of tokens, and a brain
    /// that has not read it yet would miss the deadline for a question it can answer without them.
    /// </para>
    /// <para>
    /// BUT EVERY TOOL CAN COST LESS THAN ONE. A cue picks the tools the question can use, and the brain
    /// has read one block ahead of time: all of them (<see cref="PrimeToolsAsync"/>). The calculator
    /// alone is another block, 459 tokens to read from nothing, so <paramref name="whole"/> is offered
    /// instead when that is what the brain holds. Left out, a sum could never begin a tool call on the
    /// P30, and the tool turn that follows one would never be asked for.
    /// </para>
    /// <para>
    /// THE NOTES HAVE A CEILING OF THEIR OWN (2026-12-12): half of the whole answer's time
    /// (<see cref="GenerationOptions.AnswerWithin"/>), never the first word's. Under it they stand as they always
    /// did; over it they are cut - the standing notes first, then the oldest of what was found - and left out only
    /// when nothing worth reading fits. On StarDust, reading a token every two and a half seconds, 536 characters
    /// of notes were six minutes before a word, with no ceiling at all.
    /// </para>
    /// <para>
    /// AND THE ANSWER IS AS LONG AS WHAT IS LEFT HOLDS (2026-12-12): what the answer has, less what this turn reads,
    /// at the speed this brain has measured writing here - never shorter than a couple of sentences. A caller that
    /// allowed 512 tokens on StarDust allowed twenty-one minutes of writing, for a wait of ten. A brain that has written
    /// nothing since it was loaded goes by what the service remembers of its writing (<paramref name="writeCost"/>,
    /// <see cref="WritePace"/>), not by how fast it reads.
    /// </para>
    /// </remarks>
    private PreparedTurn Fit(PreparedTurn turn, IReadOnlyList<ToolDefinition> whole, IChatGenerator? generator, TimeSpan? within,
        string? conversation = null, TimeSpan? answerWithin = null, TimeSpan? writeCost = null)
    {
        if (generator is not IReadingGenerator reader || reader.ReadCost is not { Ticks: > 0 } cost) return turn;
        if (within is null && answerWithin is null) return turn;

        var messages = turn.Messages;
        var tools = turn.Tools;
        var pace = WritePace(reader, cost, writeCost);
        var started = Stopwatch.GetTimestamp();
        var can = within is { } time ? (int)(time / cost) : int.MaxValue;
        var most = answerWithin is { } all ? (int)(all * NotesShare / cost) : int.MaxValue;
        var standingMost = answerWithin is { } span ? (int)(span * StandingShare / cost) : int.MaxValue;
        var before = reader.Unread(messages, tools, conversation);

        // WHAT THE TURN WILL ACTUALLY READ, IN TOKENS, SAID BEFORE IT IS READ (2026-12-12). The prompt line
        // above is in characters and comes before this cut; on StarDust nothing said how many tokens a turn
        // would read, or how much of it was tools or notes, until the engine stopped at the deadline.
        if (turn.Tools.Count == 0 && OldestExchange(messages) is null && turn.Notes is null)
            return Done(messages, tools, before, keptNotes: false);   // nothing here can be left out
        if (before <= can && before <= most && (turn.Notes is null || answerWithin is null))
            return Done(messages, tools, before, keptNotes: turn.Notes is not null);

        var unread = before;
        var left = 0;

        // EVERY TOOL, WHEN THE BRAIN HOLDS THEM ALL AND READS FOR LESS THAN ANY PART OF THEM: more for less, whatever the time.
        if (whole.Count > tools.Count && tools.Count > 0 && reader.Unread(messages, whole, conversation) is var every && every < unread)
        {
            tools = whole;
            unread = every;
        }
        if (unread > can)
        {
            if (unread > can && tools.Count > 0 && reader.Unread(messages, System.Array.Empty<ToolDefinition>(), conversation) is var none && none < unread)
            {
                tools = System.Array.Empty<ToolDefinition>();
                unread = none;
            }

            // NEVER BELOW WHAT THE QUESTION COSTS WITH NO HISTORY AT ALL (2026-12-12). History the brain already holds
            // reads for nothing, and cutting it cannot make the turn cheaper than its question: on StarDust the question
            // alone is more than the three seconds a first word has, so every exchange went - held or not - and a
            // follow-up was answered as if nothing had been said before it.
            var floor = unread;
            if (unread > can && OldestExchange(messages) is not null)
            {
                var bare = new List<ChatMessage>(messages);
                while (OldestExchange(bare) is { } gone) bare.RemoveRange(gone.Start, gone.Count);
                floor = reader.Unread(bare, tools, conversation);
            }
            var budget = Math.Max(can, floor);

            // WHERE THE LAST TURN WAS CUT, FIRST. Each look writes the whole turn out, on the way to an
            // answer somebody is waiting for: one look per exchange took 119 ms by the eighth question of a
            // talk on the P30 on 2026-11-06. A talk grows at its end, so that place is nearly always this one.
            if (unread > budget && Volatile.Read(ref _leftOut) is > 0 and var last)
            {
                var shorter = new List<ChatMessage>(messages);
                var gone = 0;
                while (gone < last && OldestExchange(shorter) is { } oldest)
                {
                    shorter.RemoveRange(oldest.Start, oldest.Count);
                    gone += oldest.Count;
                }
                if (reader.Unread(shorter, tools, conversation) is var rest && rest <= budget)
                {
                    messages = shorter;
                    left = gone;
                    unread = rest;
                }
            }

            while (unread > budget && OldestExchange(messages) is { } oldest)
            {
                messages.RemoveRange(oldest.Start, oldest.Count);
                left += oldest.Count;
                unread = reader.Unread(messages, tools, conversation);
            }
            Volatile.Write(ref _leftOut, left);
        }

        // AND THE NOTES, UNDER THEIR OWN CEILING (2026-12-12): cut to what half the answer's time reads, the standing
        // ones first, and left out only when nothing worth reading fits. The question is never cut.
        var notesKept = turn.Notes is not null;
        var notesCut = false;
        if (turn.Notes is { } parts && (unread > most || standingMost < int.MaxValue))
            (messages, unread, notesKept, notesCut) = CutNotes(messages, tools, parts, unread, most, standingMost, reader, conversation);

        CircleAI.Core.Logging.CircleLog.Info("Context", string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"the turn held {before} tokens to read; {(can == int.MaxValue ? "no first-word limit" : $"{can} fit before a first word")}, {(most == int.MaxValue ? "no ceiling" : $"{most} at most")}, at {cost.TotalMilliseconds:F0} ms each: {left} older messages left out{(tools.Count == 0 && turn.Tools.Count > 0 ? ", and its tools" : tools.Count > turn.Tools.Count ? ", every tool offered, which the brain holds" : string.Empty)}{(turn.Notes is not null && !notesKept ? ", and its notes" : notesCut ? ", its notes cut" : string.Empty)}, {unread} to read, worked out in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms"));
        return Done(messages, tools, unread, notesKept);

        // The turn as it will be read, said in the brain's own tokens, with the answer it has room to write.
        PreparedTurn Done(List<ChatMessage> read, IReadOnlyList<ToolDefinition> offered, int total, bool keptNotes)
        {
            var toolTokens = offered.Count > 0 ? total - reader.Unread(read, System.Array.Empty<ToolDefinition>(), conversation) : 0;
            var noteTokens = keptNotes && turn.Notes is { } n && Lean(read, n) is { } plain
                ? total - reader.Unread(plain, offered, conversation)
                : 0;
            var writes = Afford(total);
            CircleAI.Core.Logging.CircleLog.Info("Context", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the turn reads {total} tokens - tools {Math.Max(0, toolTokens)} ({offered.Count} offered), notes {Math.Max(0, noteTokens)}, the rest the question and what is not yet held - at {cost.TotalMilliseconds:F0} ms each{HeldTo(reader)}, about {total * cost.TotalSeconds:F0} s{(writes is { } w ? $"; then writes {w} tokens at most in three quarters of the time left, at {pace.Pace.TotalMilliseconds:F0} ms each ({pace.From})" : string.Empty)}"));
            return new PreparedTurn(read, offered, MaxTokens: writes, ToRead: total);
        }

        // What three quarters of the rest of the answer's time writes at this brain's writing speed (WritePace, WritingShare).
        // Null with no whole time given.
        int? Afford(int total)
        {
            if (answerWithin is not { } answer) return null;
            var writing = answer - TimeSpan.FromTicks(cost.Ticks * (long)total);
            return Math.Max(SmallestAnswer, (int)(writing * WritingShare / pace.Pace));
        }
    }

    /// <summary>The share of the writing time left that an answer is sized to; the rest is kept in hand.</summary>
    /// <remarks>
    /// AN ANSWER SIZED TO THE LAST SECOND ENDS AT IT (StarDust, 2026-12-13). Sized to all the time left at the speed last
    /// measured, a watch that grew hotter while it wrote - 2.7 s a word, then 4.0; 6.7, then 11.7 - was stopped at its
    /// end in mid-sentence twice, 43 and 36 words in. A quarter of the time is kept for the answer to slow down in.
    /// </remarks>
    private const double WritingShare = 0.75;

    /// <summary>
    /// How long one token of an answer takes <paramref name="reader"/> to write, and where that comes from: as it measured
    /// its own writing since it was loaded; else as the service remembers it (<paramref name="remembered"/>,
    /// <see cref="GenerationOptions.WriteCost"/>); else as this device remembers it (<see cref="BrainSpeed"/>); else at its
    /// reading speed, the only measure such a brain has. All of it at the speed the processor is allowed now
    /// (<see cref="IReadingGenerator.SpeedAllowed"/>), which the brain's own measures are told at already.
    /// </summary>
    /// <remarks>
    /// THE FIRST ANSWER AFTER A LOAD WENT BY THE READING SPEED (2026-12-12). The inference process keeps no memory of the
    /// device's speeds, and a brain loaded a moment ago - after a heat step, after Android took its process - has measured
    /// none of its own; on StarDust it read a token in 2.5 s and wrote one in 2.9 to 3.8, so every first answer was allowed
    /// more words than its time could write. The service, which outlives the brain's process, remembers.
    /// </remarks>
    private (TimeSpan Pace, string From) WritePace(IReadingGenerator reader, TimeSpan readCost, TimeSpan? remembered)
    {
        if (reader.WriteCost is { Ticks: > 0 } wrote) return (wrote, "measured");
        var allowed = reader.SpeedAllowed;
        if (TokenCost.Remembered(remembered, allowed) is { } kept) return (kept, "remembered");
        try
        {
            if (!string.IsNullOrWhiteSpace(_options.ModelId) && BrainSpeed.AtFullSpeedOf(_options.ModelId!) is > 0 and var perSecond
                && TokenCost.Remembered(TimeSpan.FromSeconds(1 / perSecond), allowed) is { } here)
                return (here, "remembered here");
        }
        catch { /* a memory that will not answer leaves the reading speed */ }
        return (readCost, "its reading speed");
    }

    /// <summary>The share of an answer's whole time its notes may take to read; the rest is the question's and the answer's.</summary>
    private const double NotesShare = 0.5;

    /// <summary>The fewest tokens an answer is sized to: a couple of sentences, whatever the clock says.</summary>
    private const int SmallestAnswer = 32;

    /// <summary>The fewest characters of notes worth reading; less than this and the notes are left out.</summary>
    private const int SmallestNote = 80;

    /// <summary>
    /// The turn with its notes cut to fit in <paramref name="most"/> tokens: the standing notes first - persona, mood,
    /// device, the same for any question - then what was found for the question, from its end, on a whole sentence;
    /// none when nothing worth reading fits. Each try is one look.
    /// </summary>
    private static (List<ChatMessage> Messages, int Unread, bool Kept, bool Cut) CutNotes(List<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools, TurnNotes parts, int unread, int most, int standingMost, IReadingGenerator reader,
        string? conversation)
    {
        if (Lean(messages, parts) is not { } lean) return (messages, unread, true, false);
        var bare = reader.Unread(lean, tools, conversation);
        if (bare >= unread) return (messages, unread, true, false);   // the notes are held already: they cost nothing

        // THE STANDING NOTES GO FIRST - when the notes are over their ceiling, or when they alone cost more than the tenth of
        // the answer's time that persona, mood and device are worth: what was found for the question is what notes are for.
        var found = parts.FoundAt <= 0 ? parts.Notes
            : parts.FoundAt >= parts.Notes.Length ? string.Empty
            : parts.Notes[parts.FoundAt..].Trim();
        var current = unread;
        var currentMessages = messages;
        var cut = false;
        if (parts.FoundAt > 0)
        {
            var withFound = found.Length > 0 ? With(messages, parts, found) ?? lean : lean;
            var foundCost = found.Length > 0 ? reader.Unread(withFound, tools, conversation) : bare;
            if (unread > most || unread - foundCost > standingMost)
            {
                if (found.Length == 0) return (lean, bare, false, true);
                (currentMessages, current, cut) = (withFound, foundCost, true);
            }
        }
        if (current <= most) return (currentMessages, current, true, cut);

        // THEN WHAT WAS FOUND, FROM ITS END, ON A WHOLE SENTENCE, AS FAR AS ITS SHARE OF THE TIME READS.
        if (found.Length < SmallestNote) return (lean, bare, false, true);
        var noteTokens = current - bare;
        var room = most - bare;
        var keep = room <= 0 || noteTokens <= 0 ? 0 : (int)((long)found.Length * room / noteTokens);
        for (var tries = 0; tries < 4 && keep >= SmallestNote; tries++, keep = keep * 4 / 5)
        {
            if (FirstSentencesWithin(found, keep) is not { } kept || With(messages, parts, kept) is not { } shorter) break;
            var cost = reader.Unread(shorter, tools, conversation);
            if (cost <= most) return (shorter, cost, true, true);
        }
        return (lean, bare, false, true);
    }

    /// <summary>The share of an answer's whole time the standing notes - persona, mood, device - are worth reading for.</summary>
    private const double StandingShare = 0.1;

    /// <summary>
    /// <paramref name="notes"/> within <paramref name="keep"/> characters, ending on a whole sentence or a whole line; null
    /// when what is left is too little to be worth reading.
    /// </summary>
    private static string? FirstSentencesWithin(string notes, int keep)
    {
        if (notes.Length <= keep) return notes;
        for (var end = Math.Min(keep, notes.Length) - 1; end >= SmallestNote - 1; end--)
        {
            var c = notes[end];
            var endsLine = c == '\n';
            var endsSentence = c is '.' or '!' or '?' && (end + 1 >= notes.Length || char.IsWhiteSpace(notes[end + 1]));
            if (!endsLine && !endsSentence) continue;
            var kept = notes[..(endsLine ? end : end + 1)].Trim();
            return kept.Length >= SmallestNote ? kept : null;
        }
        return null;
    }

    /// <summary>The turn with its last user message read without its notes, or null when it has no such message.</summary>
    private static List<ChatMessage>? Lean(List<ChatMessage> messages, TurnNotes parts) => With(messages, parts, null);

    /// <summary>The turn with its last user message carrying <paramref name="notes"/> (none when null), or null when it has no such message.</summary>
    private static List<ChatMessage>? With(List<ChatMessage> messages, TurnNotes parts, string? notes)
    {
        var q = messages.FindLastIndex(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase));
        if (q < 0) return null;
        var turn = new List<ChatMessage>(messages);
        turn[q] = new ChatMessage("user", parts.Message(notes)) { ImageBytes = messages[q].ImageBytes };
        return turn;
    }

    /// <summary>The notes a turn's question carries, and what its last message is made of, so they can be cut.</summary>
    /// <param name="Notes">The notes: persona, mood, device, past exchanges and skills, in that order.</param>
    /// <param name="ToolNote">The tools' note for a generator without template tools; empty otherwise. Never cut with the notes.</param>
    /// <param name="Question">The question as it came.</param>
    /// <param name="FoundAt">Where in <paramref name="Notes"/> what was found for the question - past exchanges, skills - begins.</param>
    private sealed record TurnNotes(string Notes, string ToolNote, string Question, int FoundAt = 0)
    {
        /// <summary>The last user message with <paramref name="notes"/> in front of the question; without notes when null.</summary>
        public string Message(string? notes) => string.IsNullOrWhiteSpace(notes)
            ? (string.IsNullOrWhiteSpace(ToolNote) ? Question : WithNotes(ToolNote, Question))
            : WithNotes(Combine(notes, ToolNote), Question);
    }

    private int _leftOut;

    // The oldest exchange of a turn's history, where one is left: a question and what came back, up
    // to the next question. Never a system message, and never the question being asked.
    private static (int Start, int Count)? OldestExchange(List<ChatMessage> messages)
    {
        var start = messages.FindIndex(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));
        var question = messages.FindLastIndex(IsUser);
        if (start < 0 || start >= question) return null;

        var end = start + 1;
        while (end < question && !IsUser(messages[end])) end++;
        return (start, end - start);

        static bool IsUser(ChatMessage m) => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The notes and the question as one user message.</summary>
    /// <remarks>
    /// ONE FIXED SHAPE, so a model sees the same boundary every turn and the notes can
    /// never be mistaken for the question.
    /// <para>
    /// NOT "BACKGROUND". On the P30 on 2026-10-17 the 0.8B took that word to be the
    /// person's: "based on your background", "I can summarize the background as".
    /// </para>
    /// <para>
    /// MEASURED, NOT CHOSEN. "Notes - use them if they help, keep their dates and numbers
    /// exact, and do not mention them:" was answered, five times out of five on the P30 on
    /// 2026-10-20, with the rule itself: "Do not mention the notes." Four wordings were then
    /// run five times each, and against a maize note that said "in spring" every one got
    /// the season wrong; no label at all did least badly. Once the note said its months
    /// (October to December), the same evening: this wording, maize 5 of 5 right and no
    /// meal answer naming its notes; no label, maize 3 of 5 (twice "Do not worry about
    /// planting maize now") and four meal answers "based on the guidelines", "based on the
    /// provided text". What the notes are called still leaks now and then; AnswerGuard
    /// takes that out.
    /// </para>
    /// </remarks>
    internal static string WithNotes(string notes, string question)
    {
        var template = NotesTemplateForTest is { } t && t.Contains("{notes}", StringComparison.Ordinal)
                                                     && t.Contains("{question}", StringComparison.Ordinal)
            ? t
            : NotesTemplate;
        return template.Replace("{notes}", notes.Trim(), StringComparison.Ordinal)
                       .Replace("{question}", question ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>How the notes and the question are put together; "{notes}" and "{question}" are filled in.</summary>
    internal const string NotesTemplate =
        "Facts for you - use them if they help, never repeat or mention them:\n{notes}\n\nThe question: {question}";

    /// <summary>
    /// A TEST SWITCH: another wording for <see cref="NotesTemplate"/>, so wordings can be
    /// measured on a phone without a build for each. Null - the shipped wording - unless a
    /// developer has set it; ignored unless it carries both "{notes}" and "{question}".
    /// </summary>
    public static string? NotesTemplateForTest { get; set; }

    /// <summary>
    /// What the host's bridge offers. Empty when there is no bridge, so callers
    /// can ask unconditionally.
    /// </summary>
    private async Task<IReadOnlyList<ToolDefinition>> AvailableToolsAsync(CancellationToken ct)
    {
        if (_options.ToolBridge is null) return System.Array.Empty<ToolDefinition>();

        try
        {
            return await _options.ToolBridge.GetAvailableToolsAsync(ct).ConfigureAwait(false)
                   ?? System.Array.Empty<ToolDefinition>();
        }
        catch
        {
            // A failing bridge must degrade to plain chat, never break the turn.
            return System.Array.Empty<ToolDefinition>();
        }
    }

    /// <summary>
    /// Renders the registered tools into a system-prompt block. Returns empty
    /// when no bridge is configured, so callers append unconditionally.
    /// </summary>
    private async Task<string> BuildToolBlockAsync(CancellationToken ct)
    {
        var tools = await AvailableToolsAsync(ct).ConfigureAwait(false);
        return ToolPromptRenderer.Render(tools);
    }

    /// <summary>
    /// Whether this turn is worth spending the tool block on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A DELIBERATELY BLUNT TEST, and blunt in the generous direction. It asks
    /// only whether the question reaches outward — at the world, at the device,
    /// at something the model cannot know from its weights. Anything that does
    /// gets the tools; conversation, feelings, general knowledge and small talk
    /// do not.
    /// </para>
    /// <para>
    /// The costs are wildly asymmetric. A false negative loses one tool call on
    /// one turn. A false positive costs EVERY user twenty-three seconds of
    /// silence on EVERY question, because the block is re-prefilled each time —
    /// measured at 33 tokens without it against 449 with, on a phone where
    /// prefill runs ~70 ms per token. So the bar for including it is real
    /// evidence in the question, not the mere possibility of usefulness.
    /// </para>
    /// <para>
    /// Cheap and deterministic on purpose, matching the concierge router: asking
    /// a model whether the turn needs tools would cost a generation to save a
    /// prefill.
    /// </para>
    /// </remarks>
    private static bool NeedsTools(string? userQuery)
    {
        if (string.IsNullOrWhiteSpace(userQuery)) return false;

        var q = userQuery.ToLowerInvariant();
        foreach (var cue in ToolCues)
            if (q.Contains(cue.Phrase, StringComparison.Ordinal)) return true;

        return false;
    }

    /// <summary>
    /// The tools this question could actually use.
    /// </summary>
    /// <remarks>
    /// Empty means send no tool block at all, and that is the point: a cue can
    /// fire for a capability nothing registered provides. "How many days in a
    /// leap year" matches an arithmetic cue, and with no calculator registered
    /// the honest answer is that no tool helps — so the model gets none, and
    /// the turn keeps its 30-token prompt instead of paying for 300.
    /// <para>
    /// A cue with no narrowing words (see <c>Any</c>) matches everything,
    /// because "check the thing for me" genuinely does not say which tool.
    /// </para>
    /// </remarks>
    private static List<ToolDefinition> RelevantTools(
        IReadOnlyList<ToolDefinition> tools, string? userQuery)
    {
        var picked = new List<ToolDefinition>();
        if (tools.Count == 0 || string.IsNullOrWhiteSpace(userQuery)) return picked;

        var q = userQuery.ToLowerInvariant();

        foreach (var cue in ToolCues)
        {
            if (!q.Contains(cue.Phrase, StringComparison.Ordinal)) continue;

            foreach (var tool in tools)
            {
                if (tool is null || picked.Contains(tool)) continue;

                // A cue that names no serving words wants everything.
                if (cue.Serves.Length == 0) { picked.Add(tool); continue; }

                var describes = (tool.Name + " " + WhatItIsFor(tool.Description)).ToLowerInvariant();
                if (cue.Serves.Any(w => describes.Contains(w, StringComparison.Ordinal)))
                    picked.Add(tool);
            }
        }

        return picked;
    }

    /// <summary>A tool's description without the sentences that say what it is NOT for.</summary>
    /// <remarks>
    /// A TOOL'S "DO NOT USE IT FOR X" IS NOT A CUE FOR X (OPEN-GAPS E33). The search's description
    /// ends "Do not use it for arithmetic, definitions, translation, or anything already known" - the
    /// policy the model reads to leave it alone - and Maths serves "arithmetic", so every sum offered
    /// the search beside the calculator: "What is 17 times 4?" reached the C# 2B on the P30 with two
    /// tool definitions (templateTools=2) where one was wanted. A sentence is left out only when it
    /// STARTS with the refusal; the calculator's "arithmetic the model must not do in its head" says
    /// what it is for, and still counts.
    /// </remarks>
    private static string WhatItIsFor(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return string.Empty;
        var kept = new StringBuilder(description.Length);
        foreach (var sentence in description.Split(SentenceEnds, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!Refusals.Any(r => sentence.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                kept.Append(sentence).Append(". ");
        return kept.ToString();
    }

    private static readonly char[] SentenceEnds = { '.', '!', '?', ';', '\n' };

    /// <summary>How a tool's description starts a sentence about what it is not for.</summary>
    private static readonly string[] Refusals = { "do not ", "don't ", "don’t ", "dont ", "never ", "not for ", "avoid " };

    /// <summary>A phrase that means a tool is wanted, and what could serve it.</summary>
    /// <param name="Phrase">What a person says.</param>
    /// <param name="Serves">
    /// Words that identify a tool able to answer it, matched against the tool's
    /// own name and description.
    /// </param>
    /// <remarks>
    /// THE CUE KNOWS THE INTENT; THIS TELLS IT WHICH TOOL. Without the second
    /// half every cue sent the WHOLE catalogue — measured at 1 235 characters,
    /// ~300 tokens, ~10 seconds of prefill on a P30 — including tools that
    /// could not possibly help. "How many days in a leap year" was shipping the
    /// battery reader and a product price lookup.
    /// <para>
    /// Matching on the tool's own words rather than on hard-coded tool names,
    /// because the tools come from whatever bridge a host registered and this
    /// file must not know their names.
    /// </para>
    /// </remarks>
    private readonly record struct ToolCue(string Phrase, string[] Serves);

    // ------------------------------------------------------------------
    // THESE FIVE MUST STAY ABOVE ToolCues. NOT STYLE - CORRECTNESS.
    //
    // C# runs static field initialisers in TEXTUAL ORDER. They used to sit
    // BELOW ToolCues, so every cue was built while all five were still null,
    // every ToolCue got Serves = null, and RelevantTools threw
    // NullReferenceException on `cue.Serves.Length` for EVERY question carrying
    // a tool cue.
    //
    // It compiled, it had no warning, and it was invisible to every test -
    // nothing in the suite asked a tool-cue question through a real AIService.
    // On a P30 it meant "What is the weather like today?" - the first of the
    // three suggestions the chat screen offers - answered with "Object
    // reference not set to an instance of an object", every time, and the whole
    // agentic path was dead behind it. Measured 2026-09-13.
    //
    // ToolCuesAreUsableTests asserts no cue has a null Serves, so moving these
    // back fails a test rather than shipping.
    // ------------------------------------------------------------------

    private static readonly string[] Web    = { "search", "web", "internet", "news", "weather", "online" };
    private static readonly string[] Lookup = { "price", "lookup", "look up", "product", "sku", "catalog" };
    private static readonly string[] Device = { "device", "battery", "charge", "signal", "storage", "wifi", "volume", "phone" };
    private static readonly string[] Maths  = { "calculat", "math", "arithmetic", "convert", "sum", "multipl" };

    /// <summary>Matches every tool — used when the intent does not narrow it.</summary>
    private static readonly string[] Any = System.Array.Empty<string>();

    /// <summary>Words that mean the answer is not in the model's weights.</summary>
    /// <remarks>
    /// Reaching OUTWARD is the common thread — at live facts, at the device's
    /// own state, at arithmetic the model should not be trusted to do in its
    /// head. Not a list of tool names: a person asks "what's the weather", never
    /// "call get_weather".
    /// </remarks>
    private static readonly ToolCue[] ToolCues =
    {
        // Live facts the weights cannot hold. Served by anything that can reach
        // the network or look something up.
        new("weather",       Web), new("temperature", Web), new("forecast", Web),
        new("news",          Web), new("today's",     Web), new("right now", Web),
        new("current",       Web), new("latest",      Web), new("search",    Web),
        new("look up",       Web), new("google",      Web), new("exchange rate", Web),
        new("price",         Lookup),

        // The device itself.
        new("battery",  Device), new("signal",    Device), new("storage", Device),
        new("wifi",     Device), new("wi-fi",     Device), new("bluetooth", Device),
        new("volume",   Device),

        // ARITHMETIC, AND A CALCULATOR IS NOW REGISTERED (CircleAIToolBridge).
        // Its description carries the words Maths serves ("arithmetic",
        // "multiply"), so these cues offer it. The 0.6B cannot add - it answered
        // "12 times 8" with "6" on a P30 - and that question carries no
        // "calculate"/"how many", only an OPERATOR word, so the operators are
        // cues in their own right. A false positive ("New York Times", "Google
        // Plus") costs only a little prefill: the model still will not CALL a
        // calculator for a newspaper.
        new("calculate",   Maths), new("convert",    Maths),
        new("how much is", Maths), new("how many",   Maths),
        new("plus",        Maths), new("minus",      Maths),
        new("times",       Maths), new("divided",    Maths),
        new("multiplied",  Maths), new("percent",    Maths),

        // Explicit instruction to go and do something. Deliberately broad: the
        // person has asked for an action without saying which, so this is the
        // one case where offering everything is right.
        new("check ",  Any), new("find out", Any),
        new("tell me the time", Any), new("what time", Any),
    };

    /// <summary>Joins two prompt fragments, tolerating either being empty.</summary>
    private static string Combine(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))  return second ?? string.Empty;
        if (string.IsNullOrWhiteSpace(second)) return first;
        return first + "\n\n" + second;
    }

    /// <summary>
    /// The enrichment ONLY — persona, affect, device context, RAG recall and
    /// skill context — without <see cref="AIOptions.SystemPrompt"/> in front.
    /// <para>
    /// Split out from the full prompt so it can be appended to a system turn the
    /// CALLER owns. Previously enrichment and base prompt were one string, so
    /// the only options were "use ours" or "use theirs" — and a host that set
    /// its own system prompt silently lost RAG recall along with it.
    /// </para>
    /// </summary>
    /// <summary>
    /// Reports an enrichment section that failed, without failing the turn.
    /// </summary>
    /// <remarks>
    /// Console rather than a logger, for the reason given at the CIRCLEAI-PROMPT
    /// line: hosts wire a logger provider or they do not, and this sample does
    /// not — on Android this reaches logcat under the DOTNET tag, which is
    /// verified, and a LogInformation call reaches nowhere at all.
    /// </remarks>
    private static void EnrichmentFailed(string section, Exception ex)
        => Console.WriteLine($"CIRCLEAI-ENRICH {section} failed: {ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// A short, stable fingerprint of a system message.
    /// </summary>
    /// <remarks>
    /// THE PREFIX CACHE IS KEYED ON THIS TEXT, so "did the system message
    /// change" is the question that decides whether a turn costs 700 ms or six
    /// seconds — and character counts cannot answer it, because two different
    /// prompts of the same length look identical in a log. A hash can, and
    /// unlike the prompt itself it discloses nothing about the person using it.
    /// </remarks>
    private static string Fingerprint(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "empty";
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    /// <summary>The sources a turn's notes come from, in the order they are added and logged.</summary>
    private static readonly string[] NoteSources = ["persona", "mood", "device", "past exchanges", "skills"];

    /// <summary>One line on a turn's notes: how long they are, and how much each source added - no words.</summary>
    /// <remarks>A source's length counts the line breaks around its block, so the sources add up to a little more than the total.</remarks>
    internal static string NotesLine(int total, IReadOnlyList<int> sources) =>
        $"notes for this turn: {total} characters - " +
        string.Join(", ", NoteSources.Select((source, i) => $"{source} {(i < sources.Count ? sources[i] : 0)}"));

    private async Task<string> BuildEnrichmentAsync(
        string userQuery, CancellationToken ct, string? retrievalQuery = null, int[]? sources = null, bool skills = true,
        bool pastExchanges = true, bool spoken = false, int[]? foundAt = null)
    {
        var sb = new StringBuilder();
        var mark = 0;
        // How much the section just written added, into its slot - persona 0, mood 1, device 2, past exchanges 3, skills 4.
        void Added(int source)
        {
            if (sources is not null && source < sources.Length) sources[source] += sb.Length - mark;
            mark = sb.Length;
        }

        // 1. Persona hints.
        try
        {
            var persona = await EnsurePersonaAsync(ct).ConfigureAwait(false);
            var hint = persona.ToSystemPromptHint();
            if (!string.IsNullOrWhiteSpace(hint))
            {
                sb.AppendLine();
                sb.Append(hint);
            }
        }
        // NON-FATAL IS NOT THE SAME AS NOT WORTH KNOWING. Every section of the
        // enrichment swallowed its own failure, and because the enrichment goes
        // into the system message, a section that quietly failed changed the
        // prompt — and with it the prefix-cache key and the conversation's whole
        // KV prefix. Observed on the P30: the warm-up assembled
        // `enrichment=0` where the very next real turn assembled
        // `enrichment=131`, so the snapshot was written under a key nothing
        // would ever look up. Nothing threw, nothing logged, and the prompt was
        // simply different in a way that cost a full re-prefill.
        catch (Exception ex) { EnrichmentFailed("persona", ex); }
        Added(0);

        // 1b. Affect state.
        if (_options.AffectStore is not null)
        {
            try
            {
                var affect = await _options.AffectStore.LoadAsync(_options.PersonaUserId, ct).ConfigureAwait(false);
                var hint = affect.ToSystemPromptHint();
                if (!string.IsNullOrWhiteSpace(hint))
                {
                    sb.AppendLine();
                    sb.Append(hint);
                }
            }
            catch (Exception ex) { EnrichmentFailed("affect", ex); }
        }
        Added(1);

        // 2. Device context.
        var ctx = _options.DeviceContext;
        if (ctx is not null && ctx is not NullDeviceContext)
        {
            var ctxLines = new List<string>();
            // ROUNDED TO THE HOUR, deliberately. At minute precision this line
            // changed every sixty seconds, and because it sits in the system
            // message that made the whole conversation's KV cache unreusable —
            // every turn re-prefilled the transcript from the top to keep a
            // timestamp fresh that nothing was reading.
            //
            // An hour is enough for "is it morning", which is all this is for. A
            // turn that genuinely needs the time says so ("what time is it"),
            // and that hits the tool cue and gets the real clock from a tool.
            if (ctx.LocalTime.HasValue)
            {
                var hour = new DateTimeOffset(
                    ctx.LocalTime.Value.Year, ctx.LocalTime.Value.Month, ctx.LocalTime.Value.Day,
                    ctx.LocalTime.Value.Hour, 0, 0, ctx.LocalTime.Value.Offset);
                ctxLines.Add($"Local time: around {hour:yyyy-MM-dd HH:00} ({ctx.TimeZoneId ?? "UTC"})");
            }
            if (!string.IsNullOrWhiteSpace(ctx.LocationHint))
                ctxLines.Add($"Location: {ctx.LocationHint}");
            // BANDED, FOR THE SAME REASON THE CLOCK IS ROUNDED — and it is the
            // same bug, three lines further down, left behind when the clock was
            // fixed. At whole-percent precision this line changed every few
            // minutes of use, and sitting in the system message that made the
            // whole conversation's prefix unreusable: a turn could pay a full
            // re-prefill because the battery had dropped from 68% to 67%.
            //
            // Nothing reads the exact figure. It exists so the model can decline
            // to start something expensive on a dying phone, and a band answers
            // that. A question about the actual level is a tool call, the same
            // as a question about the actual time.
            if (ctx.BatteryLevel.HasValue)
            {
                var pct = (int)(ctx.BatteryLevel.Value * 100);
                var band = pct switch
                {
                    <= 10 => "critical",
                    <= 25 => "low",
                    <= 60 => "moderate",
                    <= 90 => "good",
                    _     => "full",
                };
                var charging = ctx.IsCharging == true ? " (charging)" : string.Empty;
                ctxLines.Add($"Battery: {band}{charging}");
            }
            if (!string.IsNullOrWhiteSpace(ctx.NetworkType))
                ctxLines.Add($"Network: {ctx.NetworkType}");
            if (!string.IsNullOrWhiteSpace(ctx.ActiveAppId))
                ctxLines.Add($"Active app: {ctx.ActiveAppId}");

            if (ctxLines.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("[Device context]");
                foreach (var line in ctxLines)
                    sb.AppendLine(line);
            }
        }
        Added(2);

        // WHERE WHAT WAS FOUND FOR THE QUESTION BEGINS (2026-12-12): what stands above it - persona, mood, device - is the
        // same for any question, and is the first thing cut when the notes are over their ceiling (Fit).
        var standingEnds = sb.Length;

        // WHAT TO SEARCH FOR, AS OPPOSED TO WHAT TO SAY. See
        // AIOptions.RetrievalQuery: a head may compose a prompt that carries
        // material meant for the model and not for an index - remembered facts
        // about the person, in front of a question about something else - and
        // both retrieval steps below were searching the lot.
        //
        // Guarded, because a hook that throws must not take the turn down: the
        // worst case is retrieving on the prompt, which is what happened before.
        // A PER-CALL QUESTION WINS: a shared service gets the raw question with each
        // ask (GenerationOptions.RetrievalQuery), which is better than any rule a head
        // can apply to the composed message after the fact.
        var lookFor = string.IsNullOrWhiteSpace(retrievalQuery) ? userQuery : retrievalQuery!;
        if (string.IsNullOrWhiteSpace(retrievalQuery) && _options.RetrievalQuery is not null)
        {
            try { lookFor = _options.RetrievalQuery(userQuery) ?? userQuery; }
            catch (Exception ex) { EnrichmentFailed("retrieval-query", ex); }
        }

        // 3. RAG context (relevant past exchanges).
        if (pastExchanges && _options.EpisodicMemory is not null && _options.RagTopK > 0 &&
            !string.IsNullOrWhiteSpace(lookFor))
        {
            try
            {
                var builder = EnsureRagBuilder();
                var ragBlock = await builder.BuildContextAsync(lookFor, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ragBlock))
                {
                    sb.AppendLine();
                    sb.Append(ragBlock);
                }
            }
            catch (Exception ex) { EnrichmentFailed("rag", ex); }
        }
        Added(3);

        // 4. Skill context (relevant capability definitions).
        if (skills && _options.SkillStore is not null && !string.IsNullOrWhiteSpace(lookFor))
        {
            try
            {
                var skillBuilder = EnsureSkillContextBuilder();
                var skillBlock = await skillBuilder.BuildContextAsync(lookFor, spoken, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(skillBlock))
                {
                    sb.AppendLine();
                    sb.Append(skillBlock);
                }
            }
            catch (Exception ex) { EnrichmentFailed("skills", ex); }
        }
        Added(4);

        // Each section prefixes a newline, so an empty builder would otherwise
        // hand back leading blank lines.
        var whole = sb.ToString();
        var trimmed = whole.Trim();
        if (foundAt is { Length: > 0 })
        {
            var lead = whole.Length - whole.TrimStart().Length;
            foundAt[0] = Math.Clamp(standingEnds - lead, 0, trimmed.Length);
        }
        return trimmed;
    }

    /// <summary>
    /// <see cref="AIOptions.SystemPrompt"/> followed by everything
    /// <see cref="BuildEnrichmentAsync"/> produces. Used when the caller has NOT
    /// supplied a system turn of their own.
    /// </summary>
    private async Task<string> BuildEnrichedSystemPromptAsync(
        string userQuery, CancellationToken ct)
        => Combine(_options.SystemPrompt,
                   await BuildEnrichmentAsync(userQuery, ct).ConfigureAwait(false));

    /// <summary>The host's own answer to this turn, or null to ask the model.</summary>
    /// <remarks>
    /// NARROW ON PURPOSE, TWICE OVER: it does nothing unless the host set
    /// <see cref="AIOptions.OverviewAnswer"/>, and then only for the questions
    /// <see cref="CircleAI.Core.OverviewQuestion"/> recognises - ones with no
    /// subject to retrieve on and a capability word in them. Everything else,
    /// including "who are you" and "how are you", goes to the model as before.
    ///
    /// NOT REPORTED AS INFERENCE. No generator ran, no tokens were produced, and
    /// recording a nought-millisecond turn would quietly poison every latency
    /// figure the observers collect.
    /// </remarks>
    private string? FixedAnswer(IReadOnlyList<ChatMessage> messages)
    {
        if (string.IsNullOrWhiteSpace(_options.OverviewAnswer)) return null;

        var asked = messages.LastOrDefault(m =>
            string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content;

        return CircleAI.Core.OverviewQuestion.Matches(asked) ? _options.OverviewAnswer : null;
    }


    private SkillContextBuilder EnsureSkillContextBuilder()
    {
        if (_skillContextBuilder is not null) return _skillContextBuilder;
        _skillContextBuilder = new SkillContextBuilder(_options.SkillStore!, _options.SkillTopK);
        return _skillContextBuilder;
    }

    private RagContextBuilder EnsureRagBuilder()
    {
        if (_ragBuilder is not null) return _ragBuilder;
        _ragBuilder = _options.RagBuilder
            ?? new RagContextBuilder(
                _options.EpisodicMemory!,
                embedder: null,          // recency-only until embedder is wired up
                topK: _options.RagTopK);
        return _ragBuilder;
    }

    // ------------------------------------------------------------------
    // Private — persona helpers
    // ------------------------------------------------------------------

    private async Task<PersonaState> EnsurePersonaAsync(CancellationToken ct)
    {
        if (_personaCache is not null) return _personaCache;
        if (_options.PersonaStore is null)
        {
            _personaCache = new PersonaState { UserId = _options.PersonaUserId };
            return _personaCache;
        }

        _personaCache = await _options.PersonaStore
            .LoadAsync(_options.PersonaUserId, ct)
            .ConfigureAwait(false);
        return _personaCache;
    }

    private async Task TrySavePersonaAsync()
    {
        if (_personaCache is null || _options.PersonaStore is null) return;
        try
        {
            await _options.PersonaStore
                .SaveAsync(_personaCache, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist persona state; non-fatal.");
        }
    }

    // ------------------------------------------------------------------
    // Private — episodic memory
    // ------------------------------------------------------------------

    private async Task TryStoreEpisodeAsync(
        string userText, string assistantText, CancellationToken ct)
    {
        if (_options.EpisodicMemory is null) return;
        if (string.IsNullOrWhiteSpace(userText)) return;

        try
        {
            var entry = new EpisodicMemoryEntry
            {
                UserText      = userText,
                AssistantText = assistantText,
                AppContext     = _options.DeviceContext?.ActiveAppId,
                // Embedding is left null here; a background service can
                // back-fill embeddings when the embedding model is available.
                Embedding = null,
            };
            await _options.EpisodicMemory.AddAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Episodic store write failed; non-fatal.");
        }
    }

    // ------------------------------------------------------------------
    // Private — tool call parsing
    // ------------------------------------------------------------------

    /// <summary>
    /// The first tool call in a response, or <c>null</c> when there is none.
    /// </summary>
    /// <remarks>
    /// KEPT AS A NAME, NOT AS AN IMPLEMENTATION. The parser that lived here read
    /// strict JSON out of a strictly-closed tag pair and returned null for every
    /// near miss - and a 0.6B model's tool calls are made of near misses. The
    /// reader it now calls accepts the spellings those models actually produce
    /// and, crucially, no longer invokes a tool with an EMPTY argument list when
    /// the arguments arrived as a JSON string rather than an object.
    /// <para>
    /// The agentic loop calls <see cref="ToolCallReader.ReadAll(string?, IReadOnlyList{ToolDefinition}?)"/> directly,
    /// because a reply can carry more than one call and only the first was ever
    /// run. This remains for callers that want just the first.
    /// </para>
    /// </remarks>
    internal static ToolInvocation? ParseToolCall(string response)
        => ToolCallReader.Read(response);

    // ------------------------------------------------------------------
    // Private — observer
    // ------------------------------------------------------------------

    private async ValueTask FireObserverAsync(
        Func<IAIObserver, ValueTask> action, CancellationToken ct)
    {
        if (_options.Observer is null) return;
        try { await action(_options.Observer).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* respect cancellation silently */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "IAIObserver threw; observer errors are non-fatal.");
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AIService));
    }
}
