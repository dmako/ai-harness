using AwesomeAssertions;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Harness.Infrastructure.Telemetry;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class GeneratedFilesTests
{
    [Theory]
    [InlineData("lib/data/order_dto.g.dart", true)]
    [InlineData("lib/i18n/strings_en.g.dart", true)]
    [InlineData("lib/data/order.freezed.dart", true)]
    [InlineData("lib/di/injection.config.dart", true)]
    [InlineData("lib/theme/tokens.tailor.dart", true)]
    [InlineData("lib/router/app_router.gr.dart", true)]
    [InlineData("test/order_service.mocks.dart", true)]
    [InlineData("lib/data/order.dart", false)]
    [InlineData("lib/di/config.dart", false)]
    [InlineData("lib/blog.dart", false)]
    [InlineData("bin/server.dart", false)]
    [InlineData("bin/server.g.dart", true)]
    public void RecognizesGeneratedDartFiles(string path, bool expected)
    {
        ChangeCoupling.Generated(path).Should().Be(expected);
        if (expected)
        {
            CloneExtractor.Reads(path).Should().BeFalse();
        }
    }

    [Fact]
    public void TelemetryCountsDartFilesAsDart() => TelemetryStore.Language("lib/main.dart").Should().Be("dart");
}
