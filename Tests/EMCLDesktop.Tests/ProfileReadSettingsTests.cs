using System.Buffers;
using System.Reflection;
using System.Threading.Channels;
using EMCL.Client.Association;
using EMCL.Client.Sessions;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Operations;
using EMCL.Core.Values;
using EMCL.Protocol.Acse;
using EMCL.Protocol.Apdu;
using EMCL.Transport.Channels;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class ProfileReadSettingsTests
{
    [Fact]
    public async Task RepeatedReads_RestoreOnlyWhenCapturesMatch()
    {
        var channel = new ProfileChannel();
        var session = new DlmsClientSession(channel, new ClientSessionOptions
        {
            Association = new LnAssociationOptions { Authentication = ClientAuthentication.None }
        });
        await session.AssociateAsync();
        var options = new MeterConnectionOptions("test", 1, "Wrapper", 16, 1, null, false, 1,
            "0.0.40.0.0.255", ClientAuthentication.None, "", "UTF-8", 1, 30, 3600, 1024,
            LnAssociationOptions.SupportedConformance, false, new ProtocolLimits());
        var meter = new MeterConnection(session, ClientAuthentication.None, LogicalName.Parse(options.AssociationObis),
            TimeSpan.FromHours(1), options);
        await using var vm = new MainViewModel();
        typeof(MainViewModel).GetField("connection", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, meter);
        vm.IsConnected = true;
        var obj = new MeterObjectViewModel(LogicalName.Parse("1.0.99.1.0.255"), 7, 1, "Profile Generic");
        var buffer = new AttributeViewModel(2, "buffer", null, "", true);
        obj.Attributes.Add(buffer);
        obj.Attributes.Add(new AttributeViewModel(3, "capture_objects", null, "", true));
        vm.Objects.Add(obj);
        vm.SelectedObject = obj;

        await vm.ReadProfileAsync(obj);
        var table = Assert.IsType<ProfileTableViewModel>(obj.ProfileTable);
        table.Apply("[1] > 1", table.Validate("[1] > 1").Root);
        table.ToggleSort(1, false);
        await vm.ReadAttributeAsync(buffer);
        Assert.Equal("[1] > 1", obj.ProfileTable!.Expression);
        Assert.Equal([3, 1], obj.ProfileTable.Rows.Select(row => row.Number));
        Assert.Equal("Строк: 3", obj.ProfileTableStatus);

        obj.SelectedProfileReadMode = obj.ProfileReadModes.Single(mode => mode.Mode == ProfileReadMode.Last);
        await vm.ReadProfileAsync(obj);
        Assert.Equal("[1] > 1", obj.ProfileTable!.Expression);
        Assert.Empty(obj.ProfileTable.Rows);
        await vm.ReadSelectedObjectCommand.ExecuteAsync(null);
        Assert.Equal("[1] > 1", obj.ProfileTable!.Expression);
        Assert.Equal([3, 1], obj.ProfileTable.Rows.Select(row => row.Number));

        channel.AttributeIndex = 3;
        await vm.ReadSelectedObjectCommand.ExecuteAsync(null);
        Assert.Empty(obj.ProfileTable!.Expression);
        Assert.Equal([1, 2, 3], obj.ProfileTable.Rows.Select(row => row.Number));
    }

    private sealed class ProfileChannel : IApduChannel
    {
        private readonly ApduCodec codec = new();
        private readonly Channel<ReadOnlyMemory<byte>> responses = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        public int AttributeIndex { get; set; } = 2;

        public ValueTask SendAsync(ReadOnlyMemory<byte> apdu, CancellationToken cancellationToken = default)
        {
            var request = codec.Decode(new ReadOnlySequence<byte>(apdu)).Value;
            DlmsApdu reply = request switch
            {
                AcseApdu { Kind: AcseKind.Aarq } => AcseApdu.Aare(codec.EncodeBytes(new InitiateResponse(null,
                    DlmsNegotiation.Version6, (uint)(LnAssociationOptions.SupportedConformance &
                        ~DlmsConformance.PriorityManagement), 1024))),
                AcseApdu { Kind: AcseKind.Rlrq } => AcseApdu.Release(response: true),
                LnRequest read => new LnResponse(read.Operation.Kind, read.InvokeIdAndPriority,
                    OperationResult.Ok(Read(read.Operation.Index))),
                _ => throw new InvalidOperationException()
            };
            return responses.Writer.WriteAsync(codec.EncodeBytes(reply), cancellationToken);
        }

        private DlmsValue Read(sbyte index) => index switch
        {
            2 => DlmsValue.Array(new[] { 10, 1, 2 }.Select(n =>
                DlmsValue.Structure(DlmsValue.Number(DlmsType.UInt16, n))).ToArray()),
            3 => DlmsValue.Array(DlmsValue.Structure(
                DlmsValue.Number(DlmsType.UInt16, 1), DlmsValue.Octets([0, 0, 1, 0, 0, 255]),
                DlmsValue.Number(DlmsType.Int8, AttributeIndex), DlmsValue.Number(DlmsType.UInt16, 0))),
            7 => DlmsValue.Number(DlmsType.UInt32, 0),
            _ => throw new InvalidOperationException()
        };

        public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            await responses.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
