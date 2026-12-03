using System.Drawing;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MinorShift.Emuera;
using MinorShift.Emuera.GameProc;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Platform;
using EraTW.Content;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Emuera.Tests;

public class EngineSessionTests(Xunit.Abstractions.ITestOutputHelper report)
{
    [Fact]
    [Trait("Category", "GitGud")]
    public async Task GitGudGameReachesItsTitleScreen()
    {
        string root = Path.Combine(Path.GetTempPath(), "eratw-gitgud-" + Guid.NewGuid());
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            string revision = await GitGud.GetHeadAsync(timeout.Token);
            var store = new GameContentStore(Path.Combine(root, "content"));
            var game = await GitGud.InstallAsync(store, revision, new Progress<long>(), timeout.Token);
            Assert.Equal(revision, store.Installed?.Revision);
            GlobalStatic.Reset();
            GlobalStatic.Paths = new TestPaths(game.Directory);
            GlobalStatic.Dialogs = new TestDialogs();
            ConfigData.Instance.LoadConfig(deferScriptArguments: true);
            using var console = new EmueraConsole(new TestHost());
            var stopwatch = Stopwatch.StartNew();
            console.Initialize();
            AssertHealthy(console, "Title startup");
            if (console.IsWaitingEnterKey)
                console.PressEnterKey(false, "", false);
            AssertHealthy(console, "Startup notice");
            Assert.Equal(InputType.IntValue, console.inputReq.InputType);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            report.WriteLine($"GitGud {revision} reached the title menu in {stopwatch.Elapsed.TotalSeconds:F1} s. " +
                             $"Managed heap: {GC.GetTotalMemory(false) / (1024 * 1024)} MiB. " +
                             $"Host working set: {process.WorkingSet64 / (1024 * 1024)} MiB. " +
                             $"Host peak working set: {process.PeakWorkingSet64 / (1024 * 1024)} MiB.");
            long request = console.inputReq.ID;
            console.PressEnterKey(false, "0", false);
            AssertHealthy(console, "New Game");
            Assert.True(console.inputReq.ID > request, "New Game did not advance to the next prompt.");
        }
        finally
        {
            GlobalStatic.Reset();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertHealthy(EmueraConsole console, string stage)
    {
        if (!console.IsError) return;
        var output = Output(console);
        var engineFrames = Regex.Matches(output,
            @"(?m)^\s*at ((?:MinorShift|EvilMask|System|SkiaSharp)\.[\w.<>]+)")
            .Select(match => match.Groups[1].Value);
        var exceptionTypes = Regex.Matches(output,
            @"(?m)^((?:MinorShift|EvilMask|System|SkiaSharp)\.[\w.]+Exception):")
            .Select(match => match.Groups[1].Value);
        var warningSites = console.DisplayLineList.SelectMany(line => line.Buttons)
            .Select(button => button.ErrPos).Where(position => position != null)
            .Select(position => ScriptSite(position.Filename, position.LineNo)).Distinct();
        var diagnosticKeys = new[] { typeof(EvilMask.Emuera.Lang.Error), typeof(EvilMask.Emuera.Lang.SystemLine) }
            .SelectMany(type => type.GetProperties())
            .Where(property => property.GetValue(null) is EvilMask.Emuera.Lang.TranslatableString template &&
                template.Text.Length > 8 && Regex.IsMatch(output, string.Join(".{0,250}?",
                    Regex.Split(template.Text, @"\{\d+\}").Select(Regex.Escape))))
            .Select(property => property.Name);
        var current = GlobalStatic.Process?.getCurrentLine;
        Assert.Fail($"{stage} failed. Game data loaded: {GlobalStatic.GameBaseData != null}. " +
                    $"Labels initialized: {GlobalStatic.Process?.LabelDictionary?.Initialized}. " +
                    $"Current instruction: {(current as InstructionLine)?.FunctionCode}, site {ScriptSite(current?.Position?.Filename, current?.Position?.LineNo)}. " +
                    $"Engine errors: {string.Join(", ", exceptionTypes.Concat(engineFrames))}. " +
                    $"Parser locations: {string.Join(", ", warningSites.TakeLast(20))}. " +
                    $"Diagnostic keys: {string.Join(", ", diagnosticKeys)}.");
    }

    private static string ScriptSite(string? filename, int? line)
    {
        if (string.IsNullOrEmpty(filename)) return "(none)";
        string name = Path.GetFileName(filename.Replace('\\', '/'));
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..10];
        return $"{id}{Path.GetExtension(filename)}:{line}";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedCaseGameRunsInputAndSavesOnTheWorker(bool binarySave)
    {
        string root = Path.Combine(Path.GetTempPath(), "emuera-session-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "CSV"));
        Directory.CreateDirectory(Path.Combine(root, "ERB"));
        File.WriteAllText(Path.Combine(root, "CSV", "_default.config"),
            "Max history log lines:650\nReduce argument on load:YES\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(root, "CSV", "_fixed.config"),
            "Max history log lines:700\nSearch subfolders:YES\n", Encoding.UTF8);
        foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(root, Path.GetRelativePath(Path.Combine(AppContext.BaseDirectory, "Fixtures"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        if (binarySave)
            File.WriteAllText(Path.Combine(root, "emuera.config"), "SystemSaveInBinary:YES\n", Encoding.UTF8);
        var host = new TestHost();
        using var dispatcher = new EngineDispatcher();
        Exception? error = null;
        dispatcher.UnhandledException += ex => error = ex;
        EmueraConsole? console = null;
        try
        {
            GlobalStatic.Reset();
            GlobalStatic.Paths = new TestPaths(root);
            GlobalStatic.Dialogs = new TestDialogs();
            await Run(dispatcher, () =>
            {
                ConfigData.Instance.LoadConfig(deferScriptArguments: true);
                Assert.Equal(700, Config.MaxLog);
                Assert.True(Config.SearchSubdirectory);
                Assert.False(Config.NeedReduceArgumentOnLoad);
                ConfigData.Instance.GetConfigItem(ConfigCode.SystemSaveInBinary).SetValue(binarySave);
                Config.SetConfig(ConfigData.Instance);
                console = new EmueraConsole(host) { Dispatcher = dispatcher };
                console.Initialize();
            });
            Assert.Null(error);
            Assert.True(Output(console!).Contains("READY 日本語 中文"), Output(console!));
            Assert.DoesNotContain("UNREACHABLE", Output(console!));
            Assert.Contains("FILE=1", Output(console!));
            Assert.Contains("FILES=2", Output(console!));
            Assert.Equal(InputType.IntValue, console!.inputReq.InputType);
            await Run(dispatcher, () => console.PressEnterKey(false, "42", false));
            Assert.Contains("ANSWER=42", Output(console));
            await Run(dispatcher, () =>
            {
                Assert.True(GlobalStatic.VEvaluator.SaveTo(0, "fixture"));
                var flag = GlobalStatic.VariableData.GetSystemVariableToken("FLAG");
                flag.SetValue(999L, [0L]);
                Assert.True(GlobalStatic.VEvaluator.LoadFrom(0));
                Assert.Equal(42, flag.GetIntValue(GlobalStatic.EMediator, [0L]));
                var data = GlobalStatic.VEvaluator.CheckData(0, MinorShift.Emuera.Sub.EraSaveFileType.Normal);
                Assert.Equal(1000, data.Version);
            });
            Assert.NotEmpty(Directory.GetFiles(GlobalStatic.Paths.SaveDirectory));
            await Run(dispatcher, () => console.PressEnterKey(false, "", false));
            for (int i = 0; i < 100; i++)
            {
                bool done = false;
                await Run(dispatcher, () => done = Output(console).Contains("TIMER_DONE"));
                if (done) break;
                await Task.Delay(20);
            }
            await Run(dispatcher, () =>
            {
                Assert.Contains("TIMER_DONE", Output(console));
                Assert.Equal(InputType.StrValue, console.inputReq.InputType);
                console.PressEnterKey(false, "日本語 input", false);
                Assert.Contains("TEXT=日本語 input", Output(console));
                Assert.True(console.inputReq.InputType == InputType.StrButton, Output(console));
                long request = console.inputReq.ID;
                console.PressEnterKey(false, "0", false);
                Assert.Equal(request, console.inputReq.ID);
                console.PressEnterKey(false, "OK", true);
                Assert.Contains("BUTTON=OK", Output(console));
            });
            Assert.Null(error);
        }
        finally
        {
            await Run(dispatcher, () => console?.Quit());
            dispatcher.Dispose();
            await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            GlobalStatic.Reset();
            Directory.Delete(root, true);
        }
    }

    private static string Output(EmueraConsole console) => string.Join("\n", console.DisplayLineList.Select(x => x.ToString()));

    private static Task Run(EngineDispatcher dispatcher, Action action)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            try { action(); result.SetResult(); }
            catch (Exception ex) { result.SetException(ex); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class TestPaths(string root) : IPlatformPaths
    {
        public string GameRootDirectory => root;
        public string SaveDirectory => Path.Combine(root, "private-saves");
        public string ConfigFilePath => Path.Combine(root, "emuera.config");
        public string LogDirectory => root;
    }

    private sealed class TestDialogs : IPlatformDialogs
    {
        public Task<bool> ShowYesNoAsync(string message, string title) => Task.FromResult(false);
        public Task ShowInfoAsync(string message, string title) => Task.CompletedTask;
    }

    private sealed class TestHost : IConsoleHost
    {
        public void RequestRedraw() { }
        public void BeginWaitInput() { }
        public event Action<string>? InputSubmitted { add { } remove { } }
        public int ConsoleWidth => 800;
        public int ConsoleHeight => 600;
        public void ScrollToBottom() { ScrollPosition = MaxScrollPosition; }
        public bool IsAvailable => true;
        public int ScrollPosition { get; set; }
        public int MaxScrollPosition { get; set; }
        public void SetWindowTitle(string title) { }
        public string GetWindowTitle() => "Fixture";
        public string InputBoxText { get; set; } = "";
        public bool InputBoxPositionChanged => false;
        public void ResetInputBoxPosition() { }
        public void SetInputBoxBackColor(Color color) { }
        public void ShowConfigDialog() { }
        public void SetTooltip(string text) { }
        public Point? GetConsoleRelativeCursorPosition() => null;
    }
}
