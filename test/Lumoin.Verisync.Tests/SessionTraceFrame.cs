namespace Lumoin.Verisync.Tests;

/// <summary>One recorded frame, in the terms of the model in <c>tla/SessionPair.tla</c>.</summary>
/// <param name="Kind">The model's name of the frame type.</param>
/// <param name="Number">
/// The model's number of the frame: one for the last part of a fetch or of elements and zero for an earlier one, the
/// answer part a drop follows, the count of a completion frame, one for landed and zero for refused, and otherwise zero.
/// </param>
/// <param name="After">
/// How many frames its sender had been handed when it sent this one, the one it was handling included and symbol frames
/// left out.
/// </param>
internal sealed record SessionTraceFrame(string Kind, int Number, int After);
