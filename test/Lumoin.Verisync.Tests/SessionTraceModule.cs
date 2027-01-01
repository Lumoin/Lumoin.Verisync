using System.Globalization;

namespace Lumoin.Verisync.Tests;

/// <summary>Writes recordings as the TLA+ module <c>SessionPairTraces</c>.</summary>
internal static class SessionTraceModule
{
    /// <summary>The name of the module's file in the repository's <c>tla</c> directory.</summary>
    public const string FileName = "SessionPairTraces.tla";

    /// <summary>The lines before the recordings.</summary>
    private const string Head = """
        ------------------------- MODULE SessionPairTraces -------------------------
        (*
        What two real ends of AntiEntropySession say to each other, one operator for
        each scenario. This file is generated and is not edited by hand. The test
        TheCommittedTracesAreWhatTheSessionsSay of SessionTraceTests writes it and
        fails when the sessions say anything else. To write it again, run this from
        the root of the repository:

            dotnet run --project test/Lumoin.Verisync.Tests/Lumoin.Verisync.Tests.csproj -c Debug -- --filter "FullyQualifiedName~SessionTrace" --test-parameter WriteSessionTraces=true

        The test judges only that the file is what the code says. Whether the model
        allows it is what the configurations of SessionPairTrace.tla check, so a file
        written again counts for nothing until they have run.

        A frame has the model's type and number, and after, the number of frames that
        its sender had been handed when it sent the frame, the one it was handling
        included. Frames of symbols are neither recorded nor counted. An end has
        the fields of its role record in SessionPair.tla that can be observed from
        outside the session.
        *)
        EXTENDS Naturals, Sequences

        Said(kind, number, received) == [t |-> kind, n |-> number, after |-> received]
        """;


    /// <summary>Returns the lines of the module.</summary>
    /// <param name="recordings">The recordings, in the order they are written.</param>
    /// <returns>The lines.</returns>
    public static List<SessionTraceLine> Lines(IReadOnlyList<SessionTraceRecording> recordings)
    {
        List<SessionTraceLine> lines = [.. Head.ReplaceLineEndings("\n").Split('\n').Select(text => new SessionTraceLine(text, "the head"))];
        foreach(SessionTraceRecording recording in recordings)
        {
            string scenario = recording.Scenario.Name;
            lines.Add(new SessionTraceLine(string.Empty, scenario));
            lines.Add(new SessionTraceLine($"{OperatorOf(recording.Scenario)} ==", scenario));
            AddFrames(lines, "    [toResponder |-> <<", recording.ToResponder, $"{scenario}, initiator to responder");
            AddFrames(lines, "     toInitiator |-> <<", recording.ToInitiator, $"{scenario}, responder to initiator");
            lines.Add(new SessionTraceLine($"     initiator |-> [{Common(recording.Initiator)}, dropped |-> {Text(recording.Initiator.Drops > 0)}],", $"{scenario}, the initiator's end"));
            lines.Add(new SessionTraceLine($"     responder |-> [{Common(recording.Responder)}, drops |-> {Text(recording.Responder.Drops)}]]", $"{scenario}, the responder's end"));
        }

        lines.Add(new SessionTraceLine(string.Empty, "the selector"));
        lines.Add(new SessionTraceLine("Recorded(scenario) ==", "the selector"));
        for(int i = 0; i < recordings.Count; i++)
        {
            SessionTraceScenario scenario = recordings[i].Scenario;
            lines.Add(new SessionTraceLine($"    {(i == 0 ? "CASE" : "  []")} scenario = \"{scenario.Name}\" -> {OperatorOf(scenario)}", "the selector"));
        }

        lines.Add(new SessionTraceLine(string.Empty, "the end"));
        lines.Add(new SessionTraceLine(new string('=', 77), "the end"));

        return lines;
    }


    /// <summary>Joins lines into the text of a file, each closed by a line feed.</summary>
    /// <param name="lines">The lines.</param>
    /// <returns>The text.</returns>
    public static string TextOf(IEnumerable<SessionTraceLine> lines)
    {
        return string.Concat(lines.Select(line => line.Text + "\n"));
    }


    /// <summary>Adds the frames of one direction, one on a line.</summary>
    private static void AddFrames(List<SessionTraceLine> lines, string opening, SessionTraceFrame[] frames, string place)
    {
        lines.Add(new SessionTraceLine(opening, place));
        for(int i = 0; i < frames.Length; i++)
        {
            SessionTraceFrame frame = frames[i];
            string closing = i == frames.Length - 1 ? ">>," : ",";
            lines.Add(new SessionTraceLine($"        Said(\"{frame.Kind}\", {Text(frame.Number)}, {Text(frame.After)}){closing}", $"{place}, frame {Text(i + 1)}"));
        }
    }


    /// <summary>Writes the fields both role records have.</summary>
    private static string Common(SessionTraceEndState end)
    {
        return $"st |-> \"{end.State}\", conv |-> {Text(end.IsConverged)}, refused |-> {Text(end.HasRefused)}, rejected |-> {Text(end.HasRejected)}, "
            + $"applied |-> {Text(end.Applied)}, partial |-> {Text(end.PartialFolds)}, merges |-> {Text(end.Merges)}";
    }


    /// <summary>Returns the name of the operator that holds a scenario's recording.</summary>
    private static string OperatorOf(SessionTraceScenario scenario)
    {
        return $"Recorded{char.ToUpperInvariant(scenario.Name[0])}{scenario.Name[1..]}";
    }


    /// <summary>Writes a number.</summary>
    private static string Text(int number)
    {
        return number.ToString(CultureInfo.InvariantCulture);
    }


    /// <summary>Writes a truth value.</summary>
    private static string Text(bool value)
    {
        return value ? "TRUE" : "FALSE";
    }
}
