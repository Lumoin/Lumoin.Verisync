using System.Globalization;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The tie between the anti-entropy session and its model <c>tla/SessionPair.tla</c>: what two real ends say to each
/// other is committed as a TLA+ module, and the model checker decides whether the model says it too.
/// </summary>
[TestClass]
internal sealed class SessionTraceTests
{
    /// <summary>The harness parameter that has the committed recordings written instead of compared.</summary>
    private const string WriteParameter = "WriteSessionTraces";

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>The names of the scenarios that run to a landed end.</summary>
    private static IEnumerable<object[]> LandingScenarios => SessionTraceScenario.All.Where(scenario => scenario.IsLanding).Select(scenario => new object[] { scenario.Name });


    /// <summary>
    /// The recordings committed in the <c>tla</c> directory are what the sessions say. A run given the write parameter
    /// writes them and ends inconclusive, so writing them never counts as a pass.
    /// </summary>
    [TestMethod]
    public async Task TheCommittedTracesAreWhatTheSessionsSay()
    {
        List<SessionTraceRecording> recordings = [];
        foreach(SessionTraceScenario scenario in SessionTraceScenario.All)
        {
            recordings.Add(await SessionTraceDriver.RecordAsync(scenario, TestContext.CancellationToken).ConfigureAwait(false));
        }

        List<SessionTraceLine> lines = SessionTraceModule.Lines(recordings);
        string text = SessionTraceModule.TextOf(lines);
        string path = Path.Combine(ModelDirectory(), SessionTraceModule.FileName);
        if(TestContext.Properties.TryGetValue(WriteParameter, out object? requested) && string.Equals(requested?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
        {
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), TestContext.CancellationToken).ConfigureAwait(false);
            Assert.Inconclusive($"The recordings were written to {path}. The rows of SessionPairTrace.tla have to run over them.");
        }

        string committed = File.Exists(path) ? await File.ReadAllTextAsync(path, TestContext.CancellationToken).ConfigureAwait(false) : string.Empty;
        if(committed == text)
        {
            return;
        }

        string difference = FirstDifference(lines, committed);
        TestContext.WriteLine(difference);
        Assert.Fail($"{SessionTraceModule.FileName} is not what the sessions say. {difference}");
    }


    /// <summary>
    /// Two ends that run freely say the same frames in the same order in each direction as two that are handed one frame
    /// at a time, so a recording does not owe its words to the schedule it was made under.
    /// </summary>
    /// <param name="name">The scenario.</param>
    [TestMethod]
    [DynamicData(nameof(LandingScenarios))]
    public async Task AFreeRunSaysTheSameInEachDirection(string name)
    {
        SessionTraceScenario scenario = SessionTraceScenario.Named(name);

        SessionTraceRecording recorded = await SessionTraceDriver.RecordAsync(scenario, TestContext.CancellationToken).ConfigureAwait(false);
        SessionTraceRecording free = await SessionTraceDriver.RunFreelyAsync(scenario, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSequenceEqual(Words(recorded.ToResponder), Words(free.ToResponder));
        Assert.AreSequenceEqual(Words(recorded.ToInitiator), Words(free.ToInitiator));
        Assert.AreEqual(recorded.Initiator, free.Initiator);
        Assert.AreEqual(recorded.Responder, free.Responder);
    }


    /// <summary>The parted scenario has two parts in each of its three transfers and two drops after each part of the answer.</summary>
    [TestMethod]
    public async Task ThePartedScenarioHasTwoPartsEachWayAndTwoDropsForEachPart()
    {
        SessionTraceRecording recorded = await SessionTraceDriver.RecordAsync(SessionTraceScenario.Named("parted"), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSequenceEqual(["fetch 0", "fetch 1"], Words(recorded.ToResponder, "fetch"));
        Assert.AreSequenceEqual(["elements 0", "elements 1"], Words(recorded.ToInitiator, "elements"));
        Assert.AreSequenceEqual(["drop 1", "drop 1", "drop 2", "drop 2"], Words(recorded.ToResponder, "drop"));
        Assert.AreSequenceEqual(["elements 0", "elements 1"], Words(recorded.ToResponder, "elements"));
    }


    /// <summary>Names the first line at which the committed text differs from the generated lines.</summary>
    /// <param name="lines">The generated lines.</param>
    /// <param name="committed">The committed text.</param>
    /// <returns>The place and both lines.</returns>
    private static string FirstDifference(List<SessionTraceLine> lines, string committed)
    {
        string[] committedLines = committed.Split('\n');
        int index = 0;
        while(index < lines.Count && index < committedLines.Length && lines[index].Text == committedLines[index])
        {
            index++;
        }

        string place = index < lines.Count ? lines[index].Place : "past the end";
        string said = index < lines.Count ? lines[index].Text.Trim() : "nothing";
        string held = index < committedLines.Length ? committedLines[index].Trim() : "nothing";

        return string.Create(CultureInfo.InvariantCulture, $"The first difference is at {place} (line {index + 1}): the sessions give '{said}' and the file has '{held}'.");
    }


    /// <summary>Writes the kind and the number of each frame, of every kind or of one.</summary>
    /// <param name="frames">The frames.</param>
    /// <param name="kind">The one kind to write, or none for all.</param>
    /// <returns>One text for each frame.</returns>
    private static string[] Words(SessionTraceFrame[] frames, string? kind = null)
    {
        return [.. frames.Where(frame => kind is null || frame.Kind == kind).Select(frame => string.Create(CultureInfo.InvariantCulture, $"{frame.Kind} {frame.Number}"))];
    }


    /// <summary>The repository's directory of models, found by walking up from the test assembly.</summary>
    /// <returns>That directory.</returns>
    private static string ModelDirectory()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while(directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "tla");
            if(File.Exists(Path.Combine(candidate, "SessionPair.tla")))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("The repository's tla directory was not found above the test assembly, so the recordings have nothing to be compared with.");
    }
}
