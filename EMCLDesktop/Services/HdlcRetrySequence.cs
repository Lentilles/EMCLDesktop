using System.Text.Json.Serialization;
using EMCL.Framing;
using EMCL.Framing.Hdlc.Frames;

namespace EMCLDesktop.Services;

[JsonConverter(typeof(JsonStringEnumConverter<HdlcRetryAction>))]
public enum HdlcRetryAction
{
    UseDefault,
    SendReceiveReady,
    RepeatLastFrame,
    RepeatUnacknowledgedInformationFrame,
    Stop
}

public sealed record HdlcRetryStep(
    [property: JsonRequired] HdlcRetryAction Action,
    bool OnlyAfterPreviousTimeout = false);

internal sealed class HdlcRetrySequence(IReadOnlyList<HdlcRetryStep> steps)
{
    private readonly HdlcRetryStep[] sequence = steps.ToArray();
    private HdlcLinkEvent.RetryFrameSent? previousStep;
    private bool stepSelected;

    internal static void Validate(IReadOnlyList<HdlcRetryStep>? steps, int retryCount)
    {
        if (steps is null) return;
        if (steps.Count == 0 || steps.Count > retryCount)
            throw new ArgumentException("Добавьте хотя бы один шаг HDLC и задайте число повторов не меньше числа шагов.");
        if (steps.Any(step => step is null || !Enum.IsDefined(step.Action)))
            throw new ArgumentException("Выберите корректное действие для каждого шага HDLC.");
        if (steps[0].OnlyAfterPreviousTimeout)
            throw new ArgumentException("Первый шаг HDLC не может зависеть от таймаута предыдущего кадра.");
    }

    internal HdlcRetryDecision Select(HdlcRetryContext context)
    {
        stepSelected = false;
        // A final RR can request an immediate retransmission within the same numbered attempt.
        if (context.Reason == HdlcRetryReason.PeerRequestsRetransmission || context.Attempt > sequence.Length)
            return new HdlcRetryDecision.UseDefault();

        var step = sequence[context.Attempt - 1];
        if (step.OnlyAfterPreviousTimeout &&
            (previousStep is null || previousStep.Attempt != context.Attempt - 1 ||
             !ReferenceEquals(previousStep.Frame, context.LastSentFrame) ||
             context.Reason == HdlcRetryReason.ReceiveResponseTimeout))
            return new HdlcRetryDecision.UseDefault();

        HdlcRetryDecision? decision = step.Action switch
        {
            HdlcRetryAction.UseDefault => new HdlcRetryDecision.UseDefault(),
            HdlcRetryAction.SendReceiveReady => new HdlcRetryDecision.SendFrame(new HdlcFrame(
                context.LastSentFrame.Destination, context.LastSentFrame.Source,
                HdlcControl.CreateReceiveReady(context.NextReceiveSequence), [])),
            HdlcRetryAction.RepeatLastFrame => new HdlcRetryDecision.SendFrame(context.LastSentFrame),
            HdlcRetryAction.RepeatUnacknowledgedInformationFrame
                when !context.IsInformationFrameAcknowledged && context.LastInformationFrame is { } frame
                => new HdlcRetryDecision.SendFrame(frame),
            HdlcRetryAction.Stop => new HdlcRetryDecision.Stop(),
            _ => null
        };
        stepSelected = decision is not null;
        return decision ?? new HdlcRetryDecision.UseDefault();
    }

    internal void Observe(HdlcLinkEvent linkEvent)
    {
        if (linkEvent is HdlcLinkEvent.RetryFrameSent sent)
            previousStep = stepSelected ? sent : null;
    }
}
