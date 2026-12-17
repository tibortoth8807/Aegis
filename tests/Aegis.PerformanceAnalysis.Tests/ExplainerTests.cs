using Aegis.Application.Common;
using Moq;

namespace Aegis.PerformanceAnalysis.Tests;

[TestClass]
public class ExplainerTests
{
    private static AnalysisContext Context(IReadOnlyDictionary<string, double> slowdown, IChangeSource changes, double everything = 1)
    {
        var baseline = Synthetic.Baseline("Browse", 7, Synthetic.Browse);
        var current = Synthetic.Run("Browse", "headcommit", 4242, Synthetic.Browse, slowdown, everything: everything);
        return new AnalysisContext(new RegressionDetector().Analyze(current, baseline), current, baseline, changes);
    }

    private static readonly StaticChangeSource RequestsChanged = new("a..b", new Dictionary<string, string>
    {
        ["src/Aegis.Application/Access/AccessRequestService.cs"] = "@@ -1 +1 @@\n-old\n+foreach (var r in page) await db.Employees.FirstAsync(...);\n",
        ["README.md"] = "@@ -1 +1 @@\n-a\n+b\n",
    });

    private static readonly Dictionary<string, double> RequestsSlower = new() { ["GET my requests"] = 3 };

    // ---- rule-based analyst ----

    [TestMethod]
    public async Task RulesPointAtTheFileThatMatchesTheEndpoint()
    {
        var e = await new RuleBasedExplainer().ExplainAsync(Context(RequestsSlower, RequestsChanged), default);
        var f = e.Findings.Single();
        Assert.AreEqual("GET my requests", f.Step);
        Assert.IsTrue(f.IsRealRegression);
        CollectionAssert.AreEqual(new[] { "src/Aegis.Application/Access/AccessRequestService.cs" }, f.Files.ToArray());
        Assert.AreEqual("low", f.Confidence);
    }

    [TestMethod]
    public async Task RulesCallAUniformSlowdownTheEnvironment()
    {
        var e = await new RuleBasedExplainer().ExplainAsync(Context(new Dictionary<string, double>(), StaticChangeSource.None, everything: 1.8), default);
        Assert.IsTrue(e.Findings.Count >= 5, $"{e.Findings.Count} findings");
        Assert.IsTrue(e.Findings.All(f => !f.IsRealRegression));
        StringAssert.Contains(e.Summary, "environment");
    }

    [TestMethod]
    public void StepNamesAreMatchedToFileNames()
    {
        Assert.AreEqual(1, RuleBasedExplainer.Score("GET my requests", "src/Aegis.Application/Access/AccessRequestService.cs"));
        Assert.AreEqual(1, RuleBasedExplainer.Score("GET employees (page, search)", "src/Aegis.Application/Employees/EmployeeService.cs"));
        Assert.AreEqual(0, RuleBasedExplainer.Score("GET me/counters", "src/Aegis.Application/Training/TrainingService.cs"));
    }

    // ---- AI analyst, with a scripted model ----

    private static Mock<IChatModel> Model(params string[] answers)
    {
        var model = new Mock<IChatModel>();
        model.Setup(m => m.Name).Returns("mock-model");
        var setup = model.SetupSequence(m => m.CompleteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatTurn>>(), It.IsAny<CancellationToken>()));
        foreach (var a in answers) setup = setup.ReturnsAsync(a);
        return model;
    }

    private const string FinalNPlusOne = """
        {"final": {"summary": "GET my requests issues one query per request in the page.",
          "findings": [{"step": "GET my requests", "real": true, "cause": "N+1: a query inside the foreach loop.",
                        "files": ["src/Aegis.Application/Access/AccessRequestService.cs"], "confidence": "high"}]}}
        """;

    [TestMethod]
    public async Task TheModelUsesToolsAndItsAnswerIsKept()
    {
        var model = Model(
            """{"tool": "changed_files"}""",
            "Let me look at the diff.\n```json\n{\"tool\": \"diff\", \"path\": \"src/Aegis.Application/Access/AccessRequestService.cs\"}\n```",
            FinalNPlusOne);

        var e = await new LlmExplainer(model.Object).ExplainAsync(Context(RequestsSlower, RequestsChanged), default);

        Assert.AreEqual("mock-model", e.Source);
        Assert.AreEqual(2, e.ToolCalls);
        Assert.AreEqual(0, e.Warnings.Count, string.Join("; ", e.Warnings));
        var f = e.Findings.Single();
        Assert.AreEqual("high", f.Confidence);
        StringAssert.Contains(f.Cause, "N+1");

        var last = (IReadOnlyList<ChatTurn>)model.Invocations.Last(i => i.Method.Name == nameof(IChatModel.CompleteAsync)).Arguments[1];
        Assert.IsTrue(last.Any(t => t.Role == "user" && t.Text.Contains("AccessRequestService.cs (+1 -1)")), "changed_files result was sent");
        Assert.IsTrue(last.Any(t => t.Role == "user" && t.Text.Contains("foreach (var r in page)")), "the diff was sent");
        Assert.IsTrue(last[0].Text.Contains("GET my requests | ConfirmedRegression"), "the briefing carries the detector's verdicts");
    }

    [TestMethod]
    public async Task GuardrailsDropInventedStepsAndFilesAndFlagDisagreement()
    {
        var model = Model("""
            {"final": {"summary": "s",
              "findings": [
                {"step": "GET my requests", "real": true, "cause": "loop", "files": ["src/Aegis.Application/Access/AccessRequestService.cs", "src/Made/Up.cs"], "confidence": "high"},
                {"step": "GET everything", "real": true, "cause": "?", "files": [], "confidence": "high"},
                {"step": "GET applications", "real": true, "cause": "?", "files": [], "confidence": "certain"}]}}
            """);

        var e = await new LlmExplainer(model.Object).ExplainAsync(Context(RequestsSlower, RequestsChanged), default);

        CollectionAssert.AreEqual(new[] { "GET my requests", "GET applications" }, e.Findings.Select(f => f.Step).ToArray());
        CollectionAssert.AreEqual(new[] { "src/Aegis.Application/Access/AccessRequestService.cs" }, e.Findings[0].Files.ToArray());
        Assert.AreEqual("low", e.Findings[1].Confidence, "unknown confidence values become low");
        Assert.IsTrue(e.Warnings.Any(w => w.Contains("GET everything")));
        Assert.IsTrue(e.Warnings.Any(w => w.Contains("src/Made/Up.cs")));
        Assert.IsTrue(e.Warnings.Any(w => w.Contains("'GET applications' a regression, but the statistics do not")));
    }

    [TestMethod]
    public async Task AModelThatAnswersGarbageFallsBackToTheRules()
    {
        var model = Model("Sure! The endpoint is slow because of the database.", "I think it is the database.");
        var e = await new LlmExplainer(model.Object).ExplainAsync(Context(RequestsSlower, RequestsChanged), default);
        Assert.AreEqual("rules (fallback)", e.Source);
        StringAssert.Contains(e.Warnings[0], "mock-model failed");
        Assert.AreEqual("GET my requests", e.Findings.Single().Step);
    }

    [TestMethod]
    public async Task AnUnreachableModelFallsBackToTheRules()
    {
        var model = new Mock<IChatModel>();
        model.Setup(m => m.Name).Returns("ollama:llama3.2");
        model.Setup(m => m.CompleteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatTurn>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));
        var e = await new LlmExplainer(model.Object).ExplainAsync(Context(RequestsSlower, RequestsChanged), default);
        Assert.AreEqual("rules (fallback)", e.Source);
        StringAssert.Contains(e.Warnings[0], "Connection refused");
    }

    [TestMethod]
    public async Task TheToolBudgetIsEnforced()
    {
        var answers = Enumerable.Repeat("""{"tool": "changed_files"}""", 4).Append(FinalNPlusOne).ToArray();
        var e = await new LlmExplainer(Model(answers).Object, maxToolCalls: 2).ExplainAsync(Context(RequestsSlower, RequestsChanged), default);
        Assert.AreEqual("mock-model", e.Source);
        Assert.AreEqual(4, e.ToolCalls, "counted, but calls over the budget were answered with 'give the final answer now'");
    }

    [TestMethod]
    public async Task NothingToExplainMeansNoModelCall()
    {
        var model = new Mock<IChatModel>(MockBehavior.Strict);
        model.Setup(m => m.Name).Returns("strict");
        var e = await new LlmExplainer(model.Object).ExplainAsync(Context(new Dictionary<string, double>(), RequestsChanged), default);
        Assert.AreEqual(0, e.Findings.Count);
    }

    [TestMethod]
    public void TheDistributionToolShowsTheShape()
    {
        var text = LlmExplainer.Describe([1, 2, 3, 4, 5, 6, 7, 8, 9, 2000]);
        StringAssert.Contains(text, "n 10");
        StringAssert.Contains(text, "p50 5.0");
        StringAssert.Contains(text, ">=1000 ms: 10%");
    }

    [TestMethod]
    public void JsonIsFoundInsideChatter()
    {
        using var doc = LlmExplainer.TryParse("Here you go:\n```json\n{\"tool\": \"history\", \"step\": \"x\"}\n```");
        Assert.IsNotNull(doc);
        Assert.AreEqual("history", doc.RootElement.GetProperty("tool").GetString());
        Assert.IsNull(LlmExplainer.TryParse("no json here"));
        Assert.IsNull(LlmExplainer.TryParse("{ broken"));
    }
}
