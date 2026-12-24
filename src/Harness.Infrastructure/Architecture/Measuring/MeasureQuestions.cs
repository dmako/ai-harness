using System.Collections.Concurrent;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>Asks a part's questions at the pace its server allows, storing the answers as they come (TASK-0301).</summary>
public sealed class MeasureQuestions : IDisposable
{
    /// <summary>Why files are not measured yet while the measurer works on them.</summary>
    public const string UnderWay = "being asked in the background";

    /// <summary>Why files are not measured when their server ended before they were asked.</summary>
    public const string ServerStopped = "the server that held the workspace was stopped";

    /// <summary>How long answers may stay unsaved while more come.</summary>
    public static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(5);

    private const int Attempts = 2;

    private readonly MeasurePart _part;
    private readonly MeasurePace _pace;
    private readonly Func<bool> _running;
    private readonly TimeProvider _clock;
    private readonly ConcurrentQueue<(Func<CancellationToken, Task<bool>> Ask, int Attempt)> _left;
    private readonly CancellationTokenSource _ended = new();
    private readonly Lock _gate = new();
    private long _saved;
    private int _failuresInARow;
    private string? _failure;
    private bool _leftOut;
    private string? _stopped;

    /// <param name="part">What to ask.</param>
    /// <param name="pace">The pace, shared by every part of one server.</param>
    /// <param name="running">Whether the server still runs: a question would start a stopped one again.</param>
    /// <param name="clock">Tells the time between saves.</param>
    public MeasureQuestions(MeasurePart part, MeasurePace pace, Func<bool> running, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(clock);
        (_part, _pace, _running, _clock) = (part, pace, running, clock);
        _left = new(part.Questions.Select(ask => (ask, 1)));
        _saved = clock.GetTimestamp();
    }

    public void Dispose() => _ended.Dispose();

    /// <summary>
    /// Asks until every question is answered, the server is stopped, or questions keep failing; cancelled, it keeps what
    /// was answered.
    /// </summary>
    public async Task AskAsync(CancellationToken token)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(token, _ended.Token);
        try
        {
            await Task.WhenAll(
                    Enumerable.Range(0, Math.Max(1, _part.Width)).Select(_ => WorkAsync(either.Token, token))
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _part.Save("the measuring was stopped", false);
            throw;
        }

        // a question answered at its second attempt is no failure
        var failed = _stopped is null && (_leftOut || _ended.IsCancellationRequested);
        _part.Save(_stopped ?? (failed ? _failure : null), failed);
    }

    private async Task WorkAsync(CancellationToken either, CancellationToken token)
    {
        try
        {
            while (!either.IsCancellationRequested && _left.TryDequeue(out var question))
            {
                await _pace.WaitAsync(either).ConfigureAwait(false);
                await QuestionAsync(question.Ask, question.Attempt, either, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && _ended.IsCancellationRequested)
        {
            // another question ended the asking
        }

        token.ThrowIfCancellationRequested();
    }

    private async Task QuestionAsync(
        Func<CancellationToken, Task<bool>> ask,
        int attempt,
        CancellationToken either,
        CancellationToken token
    )
    {
        try
        {
            if (!_running() || !await ask(either).ConfigureAwait(false))
            {
                Stop(ServerStopped);
                return;
            }

            Answered();
        }
        catch (ProviderException error) when (error.RateLimited)
        {
            _pace.Refused();
            _left.Enqueue((ask, attempt));
        }
        catch (Exception) when (token.IsCancellationRequested || _ended.IsCancellationRequested)
        {
            // it broke off with the asking, whose end is already known: no failure of its own
        }
        catch (Exception error)
        {
            // the server's error, a call that took too long or a connection that broke: once more, then left out
            Failed(error.Message.Split('\n')[0].Trim(), last: attempt >= Attempts);
            if (attempt < Attempts)
            {
                _left.Enqueue((ask, attempt + 1));
            }
        }
    }

    private void Answered()
    {
        lock (_gate)
        {
            _failuresInARow = 0;
            if (_clock.GetElapsedTime(_saved) < SaveEvery)
            {
                return;
            }

            _part.Save(UnderWay, false);
            _saved = _clock.GetTimestamp();
        }
    }

    /// <summary>
    /// Notes a failure, and gives up once more questions than can be under way at once failed in a row: a server that
    /// broke down fails all of those together, and the next ones find it started again.
    /// </summary>
    private void Failed(string reason, bool last)
    {
        lock (_gate)
        {
            _failure = reason;
            _leftOut |= last;
            if (++_failuresInARow < _part.Width + 3)
            {
                return;
            }
        }

        _ended.Cancel();
    }

    private void Stop(string reason)
    {
        lock (_gate)
        {
            _stopped = reason;
        }

        _ended.Cancel();
    }
}
