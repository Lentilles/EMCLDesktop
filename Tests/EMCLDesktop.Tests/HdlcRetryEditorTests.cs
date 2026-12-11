using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using EMCL.Client.Association;
using EMCL.Core.Codecs;
using EMCL.Framing;
using EMCL.Framing.Hdlc.Frames;
using EMCL.Protocol.Apdu;
using EMCL.Transport.Streams;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class HdlcRetryEditorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetrySequence_ReplaysOriginalFrameOnlyWhenMeterIsSilentAfterPoll(bool meterRespondsToPoll)
    {
        await using var vm = new MainViewModel { Host = "localhost", TcpPort = "4059", HdlcInformationFrameRetryCount = 0 };
        vm.SetHdlcRetryPresetCommand.Execute(null);
        using var snapshot = new MemoryStream();
        await vm.SaveConfigurationAsync(snapshot);
        var savedSteps = JsonNode.Parse(snapshot.ToArray())!["channel"]!["framing"]!["retrySteps"]!.AsArray();
        Assert.Equal("SendReceiveReady", savedSteps[0]!["action"]!.GetValue<string>());
        Assert.True(savedSteps[1]!["onlyAfterPreviousTimeout"]!.GetValue<bool>());

        await using var restored = new MainViewModel();
        snapshot.Position = 0;
        Assert.True(await restored.LoadConfigurationAsync(snapshot), restored.Status);
        Assert.Equal(2, restored.HdlcInformationFrameRetryCount);
        Assert.True(restored.HdlcRetryEditor.IsEnabled);
        var steps = restored.HdlcRetryEditor.Steps;
        var trace = new DiagnosticTrace();
        var framing = CreateFraming(steps.Select(step =>
            new HdlcRetryStep(step.SelectedAction.Action, step.OnlyAfterPreviousTimeout)).ToArray(), trace);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var meter = new RetryTestTransport(meterRespondsToPoll);
        await using (var channel = await HdlcApduChannel.ConnectAsync(meter, framing, cancellationToken: timeout.Token))
        {
            await channel.SendAsync(new byte[] { 0x01 }, timeout.Token);
            Assert.Equal(new byte[] { 0x42 }, (await channel.ReceiveAsync(timeout.Token))!.Value.ToArray());
        }

        var frames = meter.Requests;
        Assert.Equal(meterRespondsToPoll ? 2 : 3, frames.Count);
        Assert.True(frames[0].IsInformation);
        Assert.Equal(HdlcControl.CreateReceiveReady(0), frames[1].Control);
        if (!meterRespondsToPoll)
        {
            var codec = new HdlcCodec();
            Assert.Equal(codec.EncodeBytes(frames[0]), codec.EncodeBytes(frames[2]));
            Assert.Contains("RecoveryPollTimeout, попытка 2, отправлен I N(S)=0", trace.Snapshot());
        }
    }

    [Fact]
    public void GuardedStep_RequiresTimeoutOfTheFrameSentByThePreviousStep()
    {
        var framing = CreateFraming(
        [
            new(HdlcRetryAction.SendReceiveReady),
            new(HdlcRetryAction.RepeatUnacknowledgedInformationFrame, OnlyAfterPreviousTimeout: true)
        ]);
        var information = new HdlcFrame(HdlcAddress.Server(1), HdlcAddress.Client(16), 0x10, [0xE6, 0xE6, 0, 1]);
        var first = new HdlcRetryContext(HdlcRetryReason.InformationFrameTimeout, 1, information, information, false, 1, 0);
        var poll = Assert.IsType<HdlcRetryDecision.SendFrame>(framing.RetryPolicy!(first)).Frame;
        framing.LinkObserver!(new HdlcLinkEvent.RetryFrameSent(first.Reason, first.Attempt, poll));

        Assert.IsType<HdlcRetryDecision.UseDefault>(framing.RetryPolicy(first with
        {
            Reason = HdlcRetryReason.PeerRequestsRetransmission,
            LastSentFrame = poll
        }));
        var next = first with { Reason = HdlcRetryReason.RecoveryPollTimeout, Attempt = 2 };
        Assert.IsType<HdlcRetryDecision.UseDefault>(framing.RetryPolicy(next with { LastSentFrame = poll with { } }));
        Assert.IsType<HdlcRetryDecision.UseDefault>(framing.RetryPolicy(next with
        {
            LastSentFrame = poll,
            IsInformationFrameAcknowledged = true
        }));
        Assert.Same(information, Assert.IsType<HdlcRetryDecision.SendFrame>(
            framing.RetryPolicy(next with { LastSentFrame = poll })).Frame);

        var unguarded = CreateFraming(
        [
            new(HdlcRetryAction.SendReceiveReady),
            new(HdlcRetryAction.RepeatUnacknowledgedInformationFrame)
        ]);
        Assert.Same(information, Assert.IsType<HdlcRetryDecision.SendFrame>(
            unguarded.RetryPolicy!(next)).Frame);
    }

    [Fact]
    public async Task Editor_ReorderingMakesTheNewFirstStepUnconditional()
    {
        await using var vm = new MainViewModel();
        vm.SetHdlcRetryPresetCommand.Execute(null);
        var editor = vm.HdlcRetryEditor;
        var guarded = editor.Steps[1];

        editor.MoveStepUpCommand.Execute(guarded);

        Assert.Same(guarded, editor.Steps[0]);
        Assert.False(guarded.CanMoveUp);
        Assert.False(guarded.OnlyAfterPreviousTimeout);
        Assert.True(editor.Steps[1].CanMoveUp);
        editor.RemoveStepCommand.Execute(guarded);
        Assert.Equal(HdlcRetryAction.SendReceiveReady, Assert.Single(editor.Steps).SelectedAction.Action);
    }

    [Fact]
    public async Task LoadingOlderTemplateClearsSequenceAndInvalidImportPreservesCurrentSettings()
    {
        await using var vm = new MainViewModel { Host = "localhost", TcpPort = "4059" };
        vm.SetHdlcRetryPresetCommand.Execute(null);

        const string invalid = """
            {"channel":{"framing":{"kind":"Hdlc","informationFrameRetryCount":1,
              "retrySteps":[{"action":"SendReceiveReady","onlyAfterPreviousTimeout":true}]}}}
            """;
        using var invalidStream = new MemoryStream(Encoding.UTF8.GetBytes(invalid));
        Assert.False(await vm.LoadConfigurationAsync(invalidStream));
        Assert.Contains("Первый шаг HDLC", vm.Status);
        Assert.Equal(2, vm.HdlcRetryEditor.Steps.Count);

        using var legacyStream = new MemoryStream("""{"channel":{"framing":{"kind":"Hdlc"}}}"""u8.ToArray());
        Assert.True(await vm.LoadConfigurationAsync(legacyStream), vm.Status);
        Assert.False(vm.HdlcRetryEditor.IsEnabled);
        Assert.Empty(vm.HdlcRetryEditor.Steps);
    }

    private static ApduFraming.Hdlc CreateFraming(IReadOnlyList<HdlcRetryStep> steps, DiagnosticTrace? trace = null)
    {
        var options = new MeterConnectionOptions("localhost", 4059, "HDLC", 16, 1, null, false, 1,
            "0.0.40.0.0.255", ClientAuthentication.None, "", "UTF-8", 10, 30, 20, 65535,
            DlmsConformance.Get, false, new ProtocolLimits())
        {
            HdlcInformationFrameRetryCount = 2,
            HdlcAcknowledgementTimeoutSeconds = 0.1,
            HdlcRetrySteps = steps
        };
        return Assert.IsType<ApduFraming.Hdlc>(options.CreateFraming(trace));
    }

    private sealed class RetryTestTransport(bool meterRespondsToPoll) : IByteTransport
    {
        private readonly HdlcCodec codec = new();
        private readonly Channel<byte[]> replies = Channel.CreateUnbounded<byte[]>();

        public List<HdlcFrame> Requests { get; } = [];

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var reply = await replies.Reader.ReadAsync(cancellationToken);
            reply.AsMemory().CopyTo(buffer);
            return reply.Length;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var frame = Assert.IsType<HdlcFrame>(codec.Decode(new ReadOnlySequence<byte>(buffer)).Value);
            if (frame.Control == HdlcControl.Snrm)
                return Reply(new(frame.Source, frame.Destination, HdlcControl.Ua, []));
            if (frame.Control == HdlcControl.Disc)
                return ValueTask.CompletedTask;

            Requests.Add(frame);
            if (Requests.Count == (meterRespondsToPoll ? 2 : 3))
            {
                var response = new HdlcFrame(frame.Source, frame.Destination, 0x30, [0xE6, 0xE7, 0, 0x42]);
                if (!meterRespondsToPoll) return Reply(response);

                var acknowledgement = new HdlcFrame(frame.Source, frame.Destination, HdlcControl.CreateReceiveReady(1), []);
                return replies.Writer.WriteAsync([.. codec.EncodeBytes(acknowledgement), .. codec.EncodeBytes(response)]);
            }
            return ValueTask.CompletedTask;
        }

        private ValueTask Reply(HdlcFrame frame) => replies.Writer.WriteAsync(codec.EncodeBytes(frame));

        public ValueTask DisposeAsync()
        {
            replies.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
