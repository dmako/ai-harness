using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>Counts what reading and rendering a chart takes, and ends it at a limit.</summary>
internal sealed class HelmBudget(HelmLimits limits, CancellationToken token)
{
    /// <summary>What a copied value costs of <see cref="HelmLimits.Work"/>: about the memory it takes.</summary>
    private const int ValueCost = 64;

    private readonly long _start = Stopwatch.GetTimestamp();
    private long _work;
    private long _bytes;
    private int _files;
    private long _shareWork = limits.Work;
    private TimeSpan _shareTime = limits.Time;
    private int _steps;
    private int _depth;

    public HelmLimits Limits { get; } = limits;

    /// <summary>Starts one part of the work, which may take half of what is left and not all of it.</summary>
    public void Share()
    {
        var spent = Stopwatch.GetElapsedTime(_start);
        _shareTime = spent < Limits.Time ? spent + (Limits.Time - spent) / 2 : Limits.Time;
        _shareWork = _work + Math.Max(0, Limits.Work - _work) / 2;
    }

    /// <summary>One value read or copied.</summary>
    public void Value()
    {
        _work += ValueCost;
        if (_work > _shareWork)
        {
            throw HelmException.Limit("the chart's values grow larger than harness allows");
        }

        if (_work % (ValueCost * 1024) is 0)
        {
            Check();
        }
    }

    /// <summary>One step of the evaluation: a node, a turn of a loop, an element looked at.</summary>
    public void Step()
    {
        if ((++_steps & 0x3FF) is 0)
        {
            Check();
        }
    }

    /// <summary>
    /// Characters about to be produced, called before the memory is taken. A huge number, such as a width or a count
    /// from the chart, ends here and not in an allocation.
    /// </summary>
    public void Charge(long characters)
    {
        if (characters > _shareWork - _work)
        {
            throw HelmException.Limit("rendering produces more text and values than harness allows");
        }

        _work += characters;
        Step();
    }

    /// <summary>Values about to be produced, such as the elements of a list.</summary>
    public void Values(long count) => Charge(count > Limits.Work ? long.MaxValue : count * ValueCost);

    /// <summary>One template entered from another; <see cref="Leave"/> ends it.</summary>
    public void Enter(string template)
    {
        Stack();
        if (++_depth > Limits.Depth)
        {
            throw HelmException.Limit(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"templates include one another more than {Limits.Depth} deep, last '{template}'"
                )
            );
        }
    }

    public void Leave() => _depth--;

    /// <summary>The time left, for work that takes a timeout of its own.</summary>
    public TimeSpan Left()
    {
        Check();
        var left = _shareTime - Stopwatch.GetElapsedTime(_start);
        return left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1);
    }

    /// <summary>One file of the chart, or one entry of a packed one.</summary>
    public void File()
    {
        if (++_files > Limits.Files)
        {
            throw HelmException.Limit(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the chart has more than the {Limits.Files} files harness allows"
                )
            );
        }

        Check();
    }

    /// <summary>Bytes read from disk or unpacked.</summary>
    public void Bytes(long count)
    {
        _bytes += count;
        if (_bytes > Limits.ChartBytes)
        {
            throw HelmException.Limit(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the chart is larger than the {Limits.ChartBytes} bytes harness allows"
                )
            );
        }

        Check();
    }

    public void Check()
    {
        token.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(_start) > _shareTime)
        {
            throw HelmException.Limit(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"it took longer than harness allows: {Limits.Time.TotalSeconds:0.##} s for a chart, half of what is left for one template"
                )
            );
        }
    }

    /// <summary>Called by everything that recurses over the chart's data, which may nest without end.</summary>
    public static void Stack()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw HelmException.Limit("the chart nests values more deeply than harness allows");
        }
    }
}
