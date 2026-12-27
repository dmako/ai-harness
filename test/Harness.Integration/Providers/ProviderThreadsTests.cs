using System.Diagnostics;
using AwesomeAssertions;
using Harness.Integration.Storage;
using Xunit;

namespace Harness.Integration.Providers;

public sealed class ProviderThreadsTests
{
    /// <summary>
    /// A pending read of an idle server's output, or a write it does not take, must not hold a pool thread: with two
    /// per server a few servers once stopped every continuation and timer of a process on a small machine for seconds.
    /// </summary>
    [Fact]
    public async Task IdleProvidersLeaveThePoolsThreadsToOthers()
    {
        // a process of its own: its pool is limited to these two threads
        var start = StorageTests.WorkerStart("idle-providers");
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "2";
        using var worker = Process.Start(start)!;
        (await StorageTests.ExpectSuccess(worker)).Trim().Should().Be("free");
    }
}
