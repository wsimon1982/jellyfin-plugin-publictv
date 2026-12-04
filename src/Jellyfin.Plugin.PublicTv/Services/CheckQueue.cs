namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>
/// Work queue for channel checks with a global limit and a limit per group (group = source id, "" = own channels).
/// Jobs are de-duplicated by id, groups are served round robin (a newly added source is not starved by a large
/// one), urgent jobs go to the front of their group, and a group can be paused (e.g. while its source streams,
/// so checks never steal the provider's only connection).
/// </summary>
public sealed class CheckQueue : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GroupState> _groups = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();
    private readonly Func<string, CancellationToken, Task> _worker;
    private readonly Func<int> _globalLimit;
    private readonly Func<string, int> _groupLimit;
    private readonly Func<string, bool> _groupPaused;
    private readonly Timer _timer;
    private int _running;
    private int _next;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="CheckQueue"/> class.</summary>
    /// <param name="worker">Executes one job (id, cancellation on dispose). Exceptions are swallowed.</param>
    /// <param name="globalLimit">Maximum number of jobs running at the same time.</param>
    /// <param name="groupLimit">Maximum number of running jobs per group.</param>
    /// <param name="groupPaused">Returns true while a group must not start new jobs (re-evaluated every second).</param>
    public CheckQueue(Func<string, CancellationToken, Task> worker, Func<int> globalLimit, Func<string, int> groupLimit, Func<string, bool>? groupPaused = null)
    {
        _worker = worker;
        _globalLimit = globalLimit;
        _groupLimit = groupLimit;
        _groupPaused = groupPaused ?? (_ => false);
        _timer = new Timer(_ => Dispatch(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private CancellationTokenSource Stop { get; } = new();

    /// <summary>Gets the number of queued plus running jobs.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _jobs.Count;
            }
        }
    }

    /// <summary>Gets the number of running jobs.</summary>
    public int Running => Volatile.Read(ref _running);

    /// <summary>Gets queued plus running jobs per group.</summary>
    /// <returns>Group → count.</returns>
    public Dictionary<string, int> CountByGroup()
    {
        lock (_lock)
        {
            return _jobs.Values.GroupBy(j => j.Group).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        }
    }

    /// <summary>Queues a job. If the id is already queued or running, the existing job is shared.</summary>
    /// <param name="id">Job id (channel id).</param>
    /// <param name="group">Group key.</param>
    /// <param name="urgent">Put the job at the front of its group.</param>
    /// <returns>Completes with true after the job ran, false if it was cancelled before it started.</returns>
    public Task<bool> Enqueue(string id, string group, bool urgent = false)
    {
        Task<bool> result;
        lock (_lock)
        {
            if (_disposed)
            {
                return Task.FromResult(false);
            }

            if (_jobs.TryGetValue(id, out var existing))
            {
                if (urgent && !existing.Started && existing.Node?.List is { } queue && queue.First != existing.Node)
                {
                    queue.Remove(existing.Node);
                    queue.AddFirst(existing.Node);
                }

                return existing.Done.Task;
            }

            var job = new Job(id, group);
            if (!_groups.TryGetValue(group, out var g))
            {
                g = new GroupState();
                _groups[group] = g;
                _order.Add(group);
            }

            job.Node = urgent ? g.Queue.AddFirst(job) : g.Queue.AddLast(job);
            _jobs[id] = job;
            result = job.Done.Task;
        }

        Dispatch();
        return result;
    }

    /// <summary>Removes queued (not yet running) jobs.</summary>
    /// <param name="predicate">(id, group) → remove.</param>
    /// <returns>Number of removed jobs.</returns>
    public int Cancel(Func<string, string, bool> predicate)
    {
        var removed = new List<Job>();
        lock (_lock)
        {
            foreach (var g in _groups.Values)
            {
                for (var n = g.Queue.First; n is not null;)
                {
                    var next = n.Next;
                    if (predicate(n.Value.Id, n.Value.Group))
                    {
                        g.Queue.Remove(n);
                        _jobs.Remove(n.Value.Id);
                        removed.Add(n.Value);
                    }

                    n = next;
                }
            }
        }

        foreach (var j in removed)
        {
            j.Done.TrySetResult(false);
        }

        return removed.Count;
    }

    /// <summary>Starts as many queued jobs as the limits allow.</summary>
    public void Dispatch()
    {
        var start = new List<Job>();
        lock (_lock)
        {
            if (_disposed || _jobs.Count == 0)
            {
                return;
            }

            var global = Math.Max(1, _globalLimit());
            var paused = new Dictionary<string, bool>(StringComparer.Ordinal);
            while (_running < global && _order.Count > 0)
            {
                Job? pick = null;
                for (var i = 0; i < _order.Count && pick is null; i++)
                {
                    var idx = (_next + i) % _order.Count;
                    var key = _order[idx];
                    var g = _groups[key];
                    if (g.Queue.Count == 0 || g.Running >= Math.Max(1, _groupLimit(key)))
                    {
                        continue;
                    }

                    if (!paused.TryGetValue(key, out var p))
                    {
                        p = _groupPaused(key);
                        paused[key] = p;
                    }

                    if (p)
                    {
                        continue;
                    }

                    pick = g.Queue.First!.Value;
                    g.Queue.RemoveFirst();
                    g.Running++;
                    _next = (idx + 1) % _order.Count;
                }

                if (pick is null)
                {
                    break;
                }

                pick.Started = true;
                _running++;
                start.Add(pick);
            }

            // Drop idle groups so the round robin list stays small.
            for (var i = _order.Count - 1; i >= 0; i--)
            {
                var g = _groups[_order[i]];
                if (g.Queue.Count == 0 && g.Running == 0)
                {
                    _groups.Remove(_order[i]);
                    _order.RemoveAt(i);
                    if (_next > i)
                    {
                        _next--;
                    }
                }
            }

            if (_order.Count > 0)
            {
                _next %= _order.Count;
            }
            else
            {
                _next = 0;
            }
        }

        foreach (var job in start)
        {
            _ = Task.Run(() => RunAsync(job));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _timer.Dispose();
        Stop.Cancel();
        Cancel((_, _) => true);
        Stop.Dispose();
    }

    private async Task RunAsync(Job job)
    {
        try
        {
            await _worker(job.Id, Stop.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The worker logs its own errors; a failing job must never stop the queue.
        }
        finally
        {
            lock (_lock)
            {
                _running--;
                if (_groups.TryGetValue(job.Group, out var g))
                {
                    g.Running--;
                }

                _jobs.Remove(job.Id);
            }

            job.Done.TrySetResult(true);
            Dispatch();
        }
    }

    private sealed class Job(string id, string group)
    {
        public string Id { get; } = id;

        public string Group { get; } = group;

        public bool Started { get; set; }

        public LinkedListNode<Job>? Node { get; set; }

        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GroupState
    {
        public LinkedList<Job> Queue { get; } = new();

        public int Running { get; set; }
    }
}
