using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Serilog.Sinks.PeriodicBatching;

namespace Serilog.Sinks.BetterStackSyslog.Tests;

public class UdpSinkTests
{
    [Fact]
    public async Task KeepsSendingWhenDnsTtlExpires()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        // A zero TTL re-resolves before every batch.
        await using (var log = new LoggerConfiguration()
            .WriteTo.BetterstackUdp("127.0.0.1", port, "token", dnsTtl: TimeSpan.Zero,
                batchConfig: new PeriodicBatchingSinkOptions { BatchSizeLimit = 1, Period = TimeSpan.FromMilliseconds(10) })
            .CreateLogger())
        {
            log.Information("first");
            await Task.Delay(100);
            log.Information("second");
        }

        var first = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var second = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Encoding.UTF8.GetString(first.Buffer).Should().Contain("first");
        Encoding.UTF8.GetString(second.Buffer).Should().Contain("second");
    }

    [Fact]
    public async Task TruncatesMessagesTooBigForOneDatagram()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        // 'å' is two bytes in UTF-8, so the body alone is ~200 kB, well over the 65,507 byte UDP limit.
        var body = new string('å', 100_000);
        await using (var log = new LoggerConfiguration()
            .WriteTo.BetterstackUdp("127.0.0.1", port, "TOKEN",
                batchConfig: new PeriodicBatchingSinkOptions { BatchSizeLimit = 10, Period = TimeSpan.FromMilliseconds(10) })
            .CreateLogger())
        {
            log.Information("Small {TraceId}", "abc");
            log.Information("Big {TraceId} {Body}", "abc", body);
            log.Information("Huge property {Body}", body);
        }

        var small = Encoding.UTF8.GetString((await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5))).Buffer);
        var big = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var huge = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var bigText = Encoding.UTF8.GetString(big.Buffer);
        var hugeText = Encoding.UTF8.GetString(huge.Buffer);

        small.Should().NotContain(BetterstackFormatter.TruncatedMarker);
        big.Buffer.Length.Should().BeLessThanOrEqualTo(65_000);
        huge.Buffer.Length.Should().BeLessThanOrEqualTo(65_000);
        // Both keep the token and end with the marker; the properties are too big to keep in either.
        bigText.Should().Contain("source_token=\"TOKEN\"").And.EndWith(BetterstackFormatter.TruncatedMarker).And.Contain("Big \"abc\"");
        hugeText.Should().Contain("source_token=\"TOKEN\"").And.EndWith(BetterstackFormatter.TruncatedMarker).And.NotContain("[Parameters");
        bigText.Should().NotContain("�");
    }

    private static readonly IPAddress V4 = IPAddress.Parse("195.63.225.127");
    private static readonly IPAddress OtherV4 = IPAddress.Parse("195.63.225.128");
    private static readonly IPAddress V6 = IPAddress.Parse("2a0f:1b80:0:51::d6");

    [Fact]
    public void PrefersIpv4()
    {
        ResolvingSyslogUdpSink.Pick([V6, V4], null, keepCurrent: true).Should().Be(V4);
        ResolvingSyslogUdpSink.Pick([V6], null, keepCurrent: true).Should().Be(V6);
    }

    [Fact]
    public void MovesOffIpv6WhenIpv4Available()
    {
        ResolvingSyslogUdpSink.Pick([V6, V4], V6, keepCurrent: true).Should().Be(V4);
    }

    [Fact]
    public void StaysOnCurrentIpv4UnlessSendFailed()
    {
        ResolvingSyslogUdpSink.Pick([OtherV4, V4], V4, keepCurrent: true).Should().Be(V4);
        ResolvingSyslogUdpSink.Pick([V4, OtherV4], V4, keepCurrent: false).Should().Be(OtherV4);
        ResolvingSyslogUdpSink.Pick([V4], V4, keepCurrent: false).Should().Be(V4);
    }
}
