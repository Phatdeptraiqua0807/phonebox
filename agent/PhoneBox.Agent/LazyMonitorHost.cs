using System.Collections.Concurrent;

namespace PhoneBox.Agent;

public sealed record LazyMonitorSpec(Type ServiceType, Func<AgentConfig, bool> ShouldRun);

/// <summary>
/// Single coordinator replacing ~35 eager background <see cref="IHostedService"/> loops for optional integrations
/// (OBS, Discord, Steam, Slack, MQTT, Mail, 3D printers, NAS, lights, task boards, etc.).
/// Disabled monitors are never instantiated or JIT-compiled at startup (keeping RAM &amp; threads low and avoiding
/// loading heavy assemblies like MQTTnet/MailKit). Enabling one in Settings hot-wakes it immediately without restart;
/// disabling it stops its background loop and triggers a GC trim.
/// </summary>
public sealed class LazyMonitorHost : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ConfigStore _cfg;
    private readonly LazyMonitorSpec[] _specs;
    private readonly ILogger<LazyMonitorHost> _log;
    private readonly ConcurrentDictionary<Type, IHostedService> _running = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    public LazyMonitorHost(IServiceProvider sp, ConfigStore cfg, IEnumerable<LazyMonitorSpec> specs, ILogger<LazyMonitorHost> log)
    {
        _sp = sp;
        _cfg = cfg;
        _specs = specs.ToArray();
        _log = log;
    }

    public int ActiveCount => _running.Count;
    public int RegisteredCount => _specs.Length;

    /// <summary>Wakes the coordinator immediately after Settings saves a config change.</summary>
    public void NotifyConfigChanged()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var lastVersion = -1L;
        while (!ct.IsCancellationRequested)
        {
            var ver = _cfg.CachedVersion;
            if (ver != lastVersion)
            {
                lastVersion = ver;
                await ReconcileAsync(_cfg.Get(), ct);
            }
            try { await _wake.WaitAsync(3000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReconcileAsync(AgentConfig cfg, CancellationToken ct)
    {
        var stoppedAny = false;
        foreach (var spec in _specs)
        {
            bool want;
            try { want = spec.ShouldRun(cfg); }
            catch { want = false; }

            var isRunning = _running.TryGetValue(spec.ServiceType, out var existing);
            if (want && !isRunning)
            {
                try
                {
                    if (_sp.GetRequiredService(spec.ServiceType) is IHostedService svc)
                    {
                        await svc.StartAsync(ct);
                        _running[spec.ServiceType] = svc;
                        _log.LogInformation("lazy monitor: started {Name}", spec.ServiceType.Name);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _log.LogWarning("lazy monitor: failed to start {Name}: {Msg}", spec.ServiceType.Name, ex.Message);
                }
            }
            else if (!want && isRunning && existing is not null)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(3000);
                    await existing.StopAsync(stopCts.Token);
                }
                catch { }
                _running.TryRemove(spec.ServiceType, out _);
                stoppedAny = true;
                _log.LogInformation("lazy monitor: stopped {Name}", spec.ServiceType.Name);
            }
        }
        if (stoppedAny) MemoryTrimmer.RequestTrim(2000);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        foreach (var (type, svc) in _running.ToArray())
        {
            try { await svc.StopAsync(cancellationToken); }
            catch (Exception ex) { _log.LogDebug("lazy monitor stop {Name}: {Msg}", type.Name, ex.Message); }
            _running.TryRemove(type, out _);
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
