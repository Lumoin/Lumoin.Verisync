namespace Lumoin.Verisync.Tests;

/// <summary>What two session ends said to each other in one scenario, and where it left them.</summary>
/// <param name="Scenario">The scenario.</param>
/// <param name="ToResponder">The frames the initiator's channel accepted, in order.</param>
/// <param name="ToInitiator">The frames the responder's channel accepted, in order.</param>
/// <param name="Initiator">The initiator after its run.</param>
/// <param name="Responder">The responder after its run.</param>
internal sealed record SessionTraceRecording(
    SessionTraceScenario Scenario,
    SessionTraceFrame[] ToResponder,
    SessionTraceFrame[] ToInitiator,
    SessionTraceEndState Initiator,
    SessionTraceEndState Responder);
