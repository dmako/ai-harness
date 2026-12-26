namespace Harness.Infrastructure.Processes.Shared;

/// <summary>
/// Which call goes to a shared server first (TASK-0322): while a question is open or one of its calls is under way,
/// a background call waits, for at most <c>hold</c> each, so background work always ends. A call the server already has
/// is left to finish.
/// </summary>
internal sealed class QuestionGate(TimeSpan hold, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly HashSet<(object Owner, string Id)> _questions = [];
    private readonly List<Waiter> _waiting = [];
    private int _calls;

    /// <summary>Background calls held back now.</summary>
    internal int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count;
            }
        }
    }

    /// <summary>A connection's question begins; its gaps between two calls count as well.</summary>
    internal void Open(object owner, string id)
    {
        lock (_gate)
        {
            _questions.Add((owner, id));
        }
    }

    internal void Close(object owner, string id)
    {
        lock (_gate)
        {
            _questions.Remove((owner, id));
            ReleaseWhenQuiet();
        }
    }

    internal void CallStarted()
    {
        lock (_gate)
        {
            _calls++;
        }
    }

    internal void CallEnded()
    {
        lock (_gate)
        {
            _calls--;
            ReleaseWhenQuiet();
        }
    }

    /// <summary>Waits until a background call may go to the server; false when it was cancelled or its connection ended.</summary>
    internal Task<bool> EnterAsync(object owner, string request)
    {
        lock (_gate)
        {
            if (_questions.Count is 0 && _calls is 0)
            {
                return Task.FromResult(true);
            }

            var waiter = new Waiter(owner, request);
            _waiting.Add(waiter);
            waiter.Timer = _time.CreateTimer(_ => Expire(waiter), null, hold, Timeout.InfiniteTimeSpan);
            return waiter.Go.Task;
        }
    }

    /// <summary>A held call its client gave up; false when it is not held.</summary>
    internal bool Cancel(object owner, string request)
    {
        lock (_gate)
        {
            return End(waiter => waiter.Owner == owner && waiter.Request == request, false) > 0;
        }
    }

    /// <summary>A connection ended: its questions and held calls with it.</summary>
    internal void Leave(object owner)
    {
        lock (_gate)
        {
            End(waiter => waiter.Owner == owner, false);
            _questions.RemoveWhere(question => question.Owner == owner);
            ReleaseWhenQuiet();
        }
    }

    private void Expire(Waiter waiter)
    {
        lock (_gate)
        {
            End(held => held == waiter, true);
        }
    }

    private void ReleaseWhenQuiet()
    {
        if (_questions.Count is 0 && _calls is 0)
        {
            End(_ => true, true);
        }
    }

    private int End(Predicate<Waiter> which, bool go)
    {
        var ended = _waiting.FindAll(which);
        foreach (var waiter in ended)
        {
            _waiting.Remove(waiter);
            waiter.Timer?.Dispose();
            waiter.Go.TrySetResult(go);
        }

        return ended.Count;
    }

    private sealed class Waiter(object owner, string request)
    {
        internal object Owner { get; } = owner;
        internal string Request { get; } = request;
        internal ITimer? Timer { get; set; }
        internal TaskCompletionSource<bool> Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
