// Copyright(c) Microsoft Corporation
// All rights reserved.
//
// Licensed under the Apache License, Version 2.0 (the License); you may not use
// this file except in compliance with the License. You may obtain a copy of the
// License at http://www.apache.org/licenses/LICENSE-2.0
//
// THIS CODE IS PROVIDED ON AN  *AS IS* BASIS, WITHOUT WARRANTIES OR CONDITIONS
// OF ANY KIND, EITHER EXPRESS OR IMPLIED, INCLUDING WITHOUT LIMITATION ANY
// IMPLIED WARRANTIES OR CONDITIONS OF TITLE, FITNESS FOR A PARTICULAR PURPOSE,
// MERCHANTABILITY OR NON-INFRINGEMENT.
//
// See the Apache Version 2.0 License for specific language governing
// permissions and limitations under the License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Diagnostics;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Analysis.Modules;
using Microsoft.Python.Analysis.Types;
using Microsoft.Python.Analysis.Values;
using Microsoft.Python.Core.Logging;
using Microsoft.Python.Core.Services;
using Microsoft.Python.Parsing;
using Microsoft.Python.Parsing.Tests;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using TestUtilities;

namespace Microsoft.Python.Analysis.Tests {
    [TestClass]
    public class AnalysisCompletionTests : AnalysisTestBase {
        private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(30);
        private readonly IDiagnosticsService _diagnostics = Substitute.For<IDiagnosticsService>();
        private readonly IProgressService _progressService = Substitute.For<IProgressService>();
        private readonly IProgress _progress = Substitute.For<IProgress>();
        private readonly ILogger _log = Substitute.For<ILogger>();
        private IRunningDocumentTable _rdt;
        private IPythonAnalyzer _analyzer;

        public TestContext TestContext { get; set; }

        [TestInitialize]
        public void TestInitialize()
            => TestEnvironmentImpl.TestInitialize($"{TestContext.FullyQualifiedTestClassName}.{TestContext.TestName}");

        [TestCleanup]
        public void Cleanup() => TestEnvironmentImpl.TestCleanup();

        [TestMethod, Priority(0)]
        public async Task WaitRunsOutOnceUntilAnalysisCompletes() {
            await CreateServicesAsync();
            using (var resume = new ManualResetEventSlim()) {
                var paused = new TaskCompletionSource<bool>();
                OnFileAnalyzed(uri => {
                    paused.TrySetResult(true);
                    resume.Wait(MaxPause);
                });

                var first = _rdt.OpenDocument(TestData.GetTestSpecificUri("first.py"), "x = 1\n");
                await paused.Task;
                var second = _rdt.OpenDocument(TestData.GetTestSpecificUri("second.py"), "x = 1\n");
                await second.GetAnalysisAsync(0);

                (await _analyzer.WaitForCompleteAnalysisAsync(0, false)).Should().BeFalse();
                var next = _analyzer.WaitForCompleteAnalysisAsync(100);
                next.IsCompleted.Should().BeFalse("no full wait has run out yet");
                (await next).Should().BeFalse();
                next = _analyzer.WaitForCompleteAnalysisAsync(AnalysisTimeoutInMS);
                next.IsCompleted.Should().BeTrue("one wait has run out already");
                next.Result.Should().BeFalse();
                _analyzer.GetPendingUserFilesCount().Should().Be(2);

                resume.Set();
                await _analyzer.WaitForCompleteAnalysisAsync();
                (await _analyzer.WaitForCompleteAnalysisAsync(0)).Should().BeTrue();
                _analyzer.GetPendingUserFilesCount().Should().Be(0);

                resume.Reset();
                paused = new TaskCompletionSource<bool>();
                first.Update(new[] { DocumentChange.ReplaceAll("x = 2\n") });
                await paused.Task;
                next = _analyzer.WaitForCompleteAnalysisAsync(AnalysisTimeoutInMS);
                next.IsCompleted.Should().BeFalse("this is another analysis");
                resume.Set();
                (await next).Should().BeTrue();
            }
        }

        [TestMethod, Priority(0)]
        public async Task FileThatIsNotReadyInTimeDoesNotCancelWait() {
            await CreateServicesAsync();
            using (var resume = new ManualResetEventSlim()) {
                OnFileAnalyzed(uri => resume.Wait(MaxPause));
                var file = _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");

                var analyses = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => file.GetAnalysisAsync(50)));
                analyses.Should().OnlyContain(a => a is EmptyAnalysis);

                resume.Set();
                await _analyzer.WaitForCompleteAnalysisAsync();
            }
        }

        [TestMethod, Priority(0)]
        public async Task ModuleThatIsNeverAnalyzedDelaysCompletionOnce() {
            await CreateServicesAsync();
            var sinceFile = new System.Diagnostics.Stopwatch();
            OnFileAnalyzed(uri => sinceFile.Restart());
            _analyzer.InvalidateAnalysis(new SentinelModule("not_analyzed", Services));

            var delays = new List<long>();
            for (var i = 0; i < 4; i++) {
                _rdt.OpenDocument(TestData.GetTestSpecificUri($"file{i}.py"), "x = 1\n");
                await _analyzer.WaitForCompleteAnalysisAsync();
                delays.Add(sinceFile.ElapsedMilliseconds);
            }

            // The end of a session waits 400 ms for modules that aren't analyzed.
            delays.First().Should().BeGreaterThan(350);
            delays.Skip(1).Min().Should().BeLessThan(350);
        }

        [TestMethod, Priority(0)]
        public async Task ImportLoopIsNotCompleteAfterFirstPass() {
            await CreateServicesAsync();
            // The end of a session waits up to 400 ms for modules that aren't analyzed.
            var notAnalyzed = new SentinelModule("not_analyzed", Services);
            _analyzer.InvalidateAnalysis(notAnalyzed);
            var other = _rdt.OpenDocument(TestData.GetTestSpecificUri("other.py"), "x = 1\n");
            await other.GetAnalysisAsync(Timeout.Infinite);
            await Task.Delay(50);

            using (var resume = new ManualResetEventSlim()) {
                var paused = new TaskCompletionSource<bool>();
                var analyzed = new HashSet<Uri>();
                OnFileAnalyzed(uri => {
                    lock (analyzed) {
                        if (analyzed.Count < 2) {
                            analyzed.Add(uri);
                            return;
                        }
                    }
                    paused.TrySetResult(true);
                    resume.Wait(MaxPause);
                });

                _rdt.OpenDocument(TestData.GetTestSpecificUri("users.py"), "from orders import Order\nclass User:\n    pass\n");
                _rdt.OpenDocument(TestData.GetTestSpecificUri("orders.py"), "from users import User\nclass Order:\n    pass\n");
                await paused.Task;
                _analyzer.RemoveAnalysis(notAnalyzed);
                await Task.Delay(500);

                var completion = _analyzer.WaitForCompleteAnalysisAsync();
                completion.IsCompleted.Should().BeFalse("the files are being analyzed again");
                resume.Set();
                await completion;
            }
        }

        [TestMethod, Priority(0)]
        public async Task ModuleThatNoFileImportsDoesNotStopCompletion() {
            await CreateServicesAsync();
            var ast = Parser.CreateParser(new StringReader("x = 1\n"), PythonLanguageVersion.V38).ParseFile();
            void EnqueueUnusedModule(string name) => _analyzer.EnqueueDocumentForAnalysis(new SentinelModule(name, Services), ast, 1);

            OnFileAnalyzed(uri => {
                Thread.Sleep(300); // Progress begins with a delay.
                EnqueueUnusedModule("cancels_running_session");
            });
            _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");
            (await _analyzer.WaitForCompleteAnalysisAsync(5000)).Should().BeTrue();
            _progressService.Received(1).BeginProgress();
            _progress.Received(1).Dispose();

            EnqueueUnusedModule("comes_after_completion");
            (await _analyzer.WaitForCompleteAnalysisAsync(5000)).Should().BeTrue();
        }

        [TestMethod, Priority(0)]
        public async Task FileClosedWhileAnotherIsQueued() {
            await CreateServicesAsync();
            for (var i = 0; i < 200; i++) {
                var closed = TestData.GetTestSpecificUri($"closed{i}.py");
                _rdt.OpenDocument(closed, "x = 1\n");
                await _analyzer.WaitForCompleteAnalysisAsync();

                IDocument opened;
                using (var parsed = new ManualResetEventSlim()) {
                    var pause = i % 50 * 20; // Close the file at another moment each time.
                    var close = Task.Run(() => {
                        parsed.Wait();
                        Thread.SpinWait(pause);
                        _rdt.CloseDocument(closed);
                    });
                    opened = _rdt.OpenDocument(TestData.GetTestSpecificUri($"opened{i}.py"), "x = 1\n");
                    opened.NewAst += (s, e) => parsed.Set();
                    await opened.GetAstAsync();
                    parsed.Set();
                    await close;
                }
                (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue($"file {i} is analyzed");

                opened.Update(new[] { DocumentChange.ReplaceAll("y = 1\n") });
                (await opened.GetAnalysisAsync(3000)).GlobalScope.Variables.Names.Should().Contain("y", $"file {i} has changed");
            }
        }

        [TestMethod, Priority(0)]
        public async Task FileClosedBeforeItIsParsed() {
            await CreateServicesAsync();
            var code = string.Concat(Enumerable.Range(0, 20000).Select(i => $"x{i} = {i}\n"));
            void OpenAndClose(string name) {
                var uri = TestData.GetTestSpecificUri(name);
                _rdt.OpenDocument(uri, code);
                _rdt.CloseDocument(uri);
            }

            OpenAndClose("first.py");
            (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue("nothing is left to analyze");

            var notParsed = new SentinelModule("not_parsed", Services);
            _analyzer.InvalidateAnalysis(notParsed);
            OpenAndClose("second.py");
            (await _analyzer.WaitForCompleteAnalysisAsync(100)).Should().BeFalse("another file isn't parsed yet");
            _analyzer.RemoveAnalysis(notParsed);
            (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue("this file is closed too");

            var file = _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");
            await _analyzer.WaitForCompleteAnalysisAsync();
            using (var resume = new ManualResetEventSlim()) {
                var paused = new TaskCompletionSource<bool>();
                OnFileAnalyzed(uri => {
                    paused.TrySetResult(true);
                    resume.Wait(MaxPause);
                });
                file.Update(new[] { DocumentChange.ReplaceAll("x = 2\n") });
                await paused.Task;
                OpenAndClose("third.py");
                (await _analyzer.WaitForCompleteAnalysisAsync(100)).Should().BeFalse("another file is being analyzed");
                resume.Set();
                await _analyzer.WaitForCompleteAnalysisAsync();
            }
        }

        [TestMethod, Priority(0)]
        public async Task FileClosedBeforeItIsParsedWhileAnotherIsChanged() {
            await CreateServicesAsync();
            var code = string.Concat(Enumerable.Range(0, 3000).Select(i => $"x{i} = {i}\n"));
            var changed = _rdt.OpenDocument(TestData.GetTestSpecificUri("changed.py"), "x = -1\n");
            var users = Enumerable.Range(0, 12)
                .Select(i => _rdt.OpenDocument(TestData.GetTestSpecificUri($"user{i}.py"), "from changed import x\n"))
                .ToArray();
            await _analyzer.WaitForCompleteAnalysisAsync();

            for (var i = 0; i < 200; i++) {
                var closed = TestData.GetTestSpecificUri($"closed{i}.py");
                _rdt.OpenDocument(closed, code);
                using (var parsed = new ManualResetEventSlim()) {
                    var pause = i % 50 * 20; // Close the file at another moment each time.
                    var close = Task.Run(() => {
                        parsed.Wait();
                        Thread.SpinWait(pause);
                        _rdt.CloseDocument(closed);
                    });
                    void OnParsed(object sender, EventArgs e) => parsed.Set();
                    changed.NewAst += OnParsed;
                    changed.Update(new[] { DocumentChange.ReplaceAll($"x = {i}\n") });
                    await close;
                    changed.NewAst -= OnParsed;
                }

                await changed.GetAnalysisAsync(3000);
                (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue();
                users.Select(u => (u.GetAnyAnalysis().GlobalScope.Variables["x"].Value as IPythonConstant)?.Value)
                    .Should().OnlyContain(x => Equals(x, i), $"all files are analyzed after change {i}");
            }
        }

        [TestMethod, Priority(0)]
        public async Task SessionEndsDuringRequest() {
            await CreateServicesAsync();
            using (var resumeFirst = new ManualResetEventSlim())
            using (var resumeRequest = new ManualResetEventSlim())
            using (var resumeSecond = new ManualResetEventSlim()) {
                var firstPaused = new TaskCompletionSource<bool>();
                var requestPaused = new TaskCompletionSource<bool>();
                var secondPaused = new TaskCompletionSource<bool>();
                OnFileAnalyzed(uri => {
                    var isFirst = uri == TestData.GetTestSpecificUri("first.py");
                    (isFirst ? firstPaused : secondPaused).TrySetResult(true);
                    (isFirst ? resumeFirst : resumeSecond).Wait(MaxPause);
                });
                OnAnalysisRequested("second", () => {
                    requestPaused.TrySetResult(true);
                    resumeRequest.Wait(MaxPause);
                });

                _rdt.OpenDocument(TestData.GetTestSpecificUri("first.py"), "x = 1\n");
                await firstPaused.Task;
                _rdt.OpenDocument(TestData.GetTestSpecificUri("second.py"), "x = 1\n");
                await requestPaused.Task;
                resumeFirst.Set();
                (await _analyzer.WaitForCompleteAnalysisAsync(1000, false)).Should().BeFalse("the second file is being requested");

                resumeRequest.Set();
                await secondPaused.Task;
                (await _analyzer.WaitForCompleteAnalysisAsync(100)).Should().BeFalse("the second file is being analyzed");
                resumeSecond.Set();
                await _analyzer.WaitForCompleteAnalysisAsync();
            }
        }

        [DataRow(false)]
        [DataRow(true)]
        [DataTestMethod, Priority(0)]
        public async Task SessionsStartInOrder(bool openFourthFile) {
            await CreateServicesAsync();
            Uri GetUri(string name) => TestData.GetTestSpecificUri(name);
            using (var resume = new ManualResetEventSlim())
            using (var resumeEnd = new ManualResetEventSlim())
            using (var resumeThird = new ManualResetEventSlim(!openFourthFile)) {
                var paused = new TaskCompletionSource<bool>();
                var ended = new TaskCompletionSource<bool>();
                var pausedThird = new TaskCompletionSource<bool>();
                OnFileAnalyzed(uri => {
                    if (uri == GetUri("first.py")) {
                        paused.TrySetResult(true);
                        resume.Wait(MaxPause);
                    } else if (uri == GetUri("third.py")) {
                        pausedThird.TrySetResult(true);
                        resumeThird.Wait(MaxPause);
                    }
                });
                _log.When(l => l.Log(System.Diagnostics.TraceEventType.Verbose, Arg.Is<string>(m => m.StartsWith("Analysis version ") && !m.EndsWith("has started."))))
                    .Do(_ => {
                        if (ended.TrySetResult(true)) {
                            resumeEnd.Wait(MaxPause);
                        }
                    });

                // The first session ends, but doesn't start the next one yet, which is for the second file.
                _rdt.OpenDocument(GetUri("first.py"), "x = 1\n");
                await paused.Task;
                await _rdt.OpenDocument(GetUri("second.py"), "x = 1\n").GetAstAsync();
                resume.Set();
                await ended.Task;

                // The session for the third file is newer and starts at once.
                var third = _rdt.OpenDocument(GetUri("third.py"), "x = 1\n");
                if (openFourthFile) {
                    await pausedThird.Task;
                    var fourth = _rdt.OpenDocument(GetUri("fourth.py"), "x = 1\n");
                    await fourth.GetAstAsync();
                    resumeEnd.Set();
                    await Task.Delay(300);
                    // The session for the fourth file waits for the end of the one before.
                    _log.Received(2).Log(System.Diagnostics.TraceEventType.Verbose, Arg.Is<string>(m => m.StartsWith("Analysis version ") && m.EndsWith("has started.")));
                    resumeThird.Set();
                    await fourth.GetAnalysisAsync(3000);
                    fourth.GetAnyAnalysis().Should().NotBeOfType<EmptyAnalysis>();
                } else {
                    await third.GetAnalysisAsync(3000);
                    resumeEnd.Set();
                }
                (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue();
            }
        }

        [TestMethod, Priority(0)]
        public async Task SessionOfOlderRequestDoesNotReportEnd() {
            await CreateServicesAsync();
            var ast = Parser.CreateParser(new StringReader("x = 1\n"), PythonLanguageVersion.V38).ParseFile();
            using (var resumeFirst = new ManualResetEventSlim())
            using (var resumeSecond = new ManualResetEventSlim()) {
                // Both requests are paused right before they create their sessions.
                Task RequestAnalysis(string name, ManualResetEventSlim resume) {
                    var paused = new TaskCompletionSource<bool>();
                    var module = Substitute.For<IDocument>();
                    module.Name.Returns(name);
                    module.ModuleType.Returns(ModuleType.Library);
                    _analyzer.InvalidateAnalysis(module);
                    module.Interpreter.Returns(_ => {
                        paused.TrySetResult(true);
                        resume.Wait(MaxPause);
                        return Services.GetService<IPythonInterpreter>();
                    });
                    Task.Run(() => _analyzer.EnqueueDocumentForAnalysis(module, ast, 1));
                    return paused.Task;
                }

                await RequestAnalysis("first", resumeFirst);
                await RequestAnalysis("second", resumeSecond);
                resumeFirst.Set();
                (await _analyzer.WaitForCompleteAnalysisAsync(1000)).Should().BeFalse("the second request has no session yet");
                resumeSecond.Set();
                await _analyzer.WaitForCompleteAnalysisAsync();
            }
        }

        [DataRow(false)]
        [DataRow(true)]
        [DataTestMethod, Priority(0)]
        public async Task FileIsPendingUntilItIsParsed(bool isAnalyzedBefore) {
            await CreateServicesAsync();
            var uri = TestData.GetTestSpecificUri("file.py");
            if (isAnalyzedBefore) {
                _rdt.OpenDocument(uri, "x = 1\n");
                await _analyzer.WaitForCompleteAnalysisAsync();
            }

            using (var resume = new ManualResetEventSlim()) {
                // The parser sends its errors right before the file is parsed.
                _diagnostics
                    .When(d => d.Replace(uri, Arg.Any<IEnumerable<DiagnosticsEntry>>(), DiagnosticSource.Parser))
                    .Do(_ => resume.Wait(MaxPause));
                if (isAnalyzedBefore) {
                    _rdt.GetDocument(uri).Update(new[] { DocumentChange.ReplaceAll("x = 2\n") });
                } else {
                    _rdt.OpenDocument(uri, "x = 2\n");
                }
                (await _analyzer.WaitForCompleteAnalysisAsync(100, false)).Should().BeFalse("the file isn't parsed yet");
                _analyzer.GetPendingUserFilesCount().Should().Be(1);

                var other = TestData.GetTestSpecificUri("other.py");
                await _rdt.OpenDocument(other, "x = 1\n").GetAnalysisAsync(Timeout.Infinite);
                (await _analyzer.WaitForCompleteAnalysisAsync(1000, false)).Should().BeFalse("only the other file is analyzed");
                _rdt.CloseDocument(other);
                (await _analyzer.WaitForCompleteAnalysisAsync(100, false)).Should().BeFalse("only the other file is closed");

                resume.Set();
                (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue();
                _analyzer.GetPendingUserFilesCount().Should().Be(0);
                GetX(uri).Should().Be(2);
            }
        }

        [TestMethod, Priority(0)]
        public async Task FileChangedAgainBeforeItIsAnalyzed() {
            await CreateServicesAsync();
            var file = _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");
            await _analyzer.WaitForCompleteAnalysisAsync();

            using (var resumeFirst = new ManualResetEventSlim())
            using (var resumeSecond = new ManualResetEventSlim()) {
                var firstPaused = new TaskCompletionSource<bool>();
                var secondPaused = new TaskCompletionSource<bool>();
                OnAnalysisRequested("file", () => {
                    if (firstPaused.TrySetResult(true)) {
                        resumeFirst.Wait(MaxPause);
                    } else {
                        secondPaused.TrySetResult(true);
                        resumeSecond.Wait(MaxPause);
                    }
                });
                file.Update(new[] { DocumentChange.ReplaceAll("x = 2\n") });
                await firstPaused.Task;
                file.Update(new[] { DocumentChange.ReplaceAll("x = 3\n") });
                await secondPaused.Task;

                resumeFirst.Set();
                (await _analyzer.WaitForCompleteAnalysisAsync(1000, false)).Should().BeFalse("only the first change is analyzed");
                resumeSecond.Set();
                (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue();
                GetX(file.Uri).Should().Be(3);
            }
        }

        [TestMethod, Priority(0)]
        public async Task OlderAnalysisEndsWhenChangeIsParsed() {
            await CreateServicesAsync();
            var file = _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");
            var analysis = await file.GetAnalysisAsync(Timeout.Infinite);
            await _analyzer.WaitForCompleteAnalysisAsync();

            file.NewAst += (s, e) => ((IAnalyzable)file).NotifyAnalysisComplete(analysis);
            file.Update(new[] { DocumentChange.ReplaceAll("x = 2\n") });
            (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue();
            GetX(file.Uri).Should().Be(2);
        }

        [TestMethod, Priority(0)]
        public async Task FailedParseDoesNotStopCompletion() {
            await CreateServicesAsync();
            var file = _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");
            await _analyzer.WaitForCompleteAnalysisAsync();

            file.NewAst += (s, e) => throw new InvalidOperationException();
            file.Update(new[] { DocumentChange.ReplaceAll("x = 2\n") });
            _rdt.OpenDocument(TestData.GetTestSpecificUri("other.py"), "x = 1\n");
            (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue();
        }

        [DataRow(false)]
        [DataRow(true)]
        [DataTestMethod, Priority(0)]
        public async Task DocumentTableAnswersWhileFileIsClosed(bool reloadAll) {
            await CreateServicesAsync();
            var uri = TestData.GetTestSpecificUri("file.py");
            var isAnswered = false;
            // A thread inside of the diagnostics service calls the table, and this thread waits for that service.
            _diagnostics
                .When(d => d.Remove(uri))
                .Do(_ => isAnswered = Task.Run(() => _rdt.GetDocument(uri)).Wait(3000));

            if (reloadAll) {
                _rdt.AddModule(new ModuleCreationOptions { ModuleName = "file", Uri = uri, Content = "x = 1\n", ModuleType = ModuleType.User });
                _rdt.ReloadAll();
            } else {
                _rdt.OpenDocument(uri, "x = 1\n");
                _rdt.CloseDocument(uri);
            }
            _diagnostics.Received(1).Remove(uri);
            isAnswered.Should().BeTrue();
        }

        [TestMethod, Priority(0)]
        public async Task FileClosedWhileItIsImported() {
            await CreateServicesAsync();
            var uri = TestData.GetTestSpecificUri("file.py");
            _rdt.OpenDocument(uri, "x = 1\n");

            var table = Substitute.For<IRunningDocumentTable>();
            table.LockDocument(uri).Returns(_ => _rdt.LockDocument(uri));
            table.GetDocument(uri).Returns(_ => {
                var document = _rdt.GetDocument(uri);
                _rdt.CloseDocument(uri);
                return document;
            });
            Services.RemoveService(_rdt);
            Services.AddService(table, typeof(IRunningDocumentTable));

            var module = Services.GetService<IPythonInterpreter>().ModuleResolution.GetOrLoadModule("file");
            module.Should().NotBeNull();
            _rdt.GetDocument(uri).Should().BeSameAs(module, "a document that is removed is never analyzed again");
        }

        [TestMethod, Priority(0)]
        public async Task FileInvalidatedAfterItIsAnalyzed() {
            await CreateServicesAsync();
            var file = _rdt.OpenDocument(TestData.GetTestSpecificUri("file.py"), "x = 1\n");
            await _analyzer.WaitForCompleteAnalysisAsync();
            // The thread that opens the file does this too, and it can be slower than the analysis.
            _analyzer.InvalidateAnalysis(file);
            file.GetAnalysisAsync(Timeout.Infinite).Wait(3000).Should().BeTrue("the content hasn't changed");
        }

        [TestMethod, Priority(0)]
        public async Task CallerContinuesOutsideOfAnalyzer() {
            await CreateServicesAsync();
            _rdt.OpenDocument(TestData.GetTestSpecificUri("first.py"), "x = 1\n");
            await _analyzer.WaitForCompleteAnalysisAsync();
            // The next analysis runs on other threads and needs the lock of the analyzer.
            var second = _rdt.OpenDocument(TestData.GetTestSpecificUri("second.py"), "x = 1\n");
            second.GetAnalysisAsync(Timeout.Infinite).Wait(MaxPause).Should().BeTrue();
        }

        private async Task CreateServicesAsync() {
            var sm = CreateServiceManager();
            _progressService.BeginProgress().Returns(_progress);
            sm.AddService(_progressService, typeof(IProgressService));
            sm.AddService(_diagnostics, typeof(IDiagnosticsService));
            sm.AddService(_log, typeof(ILogger));
            await CreateServicesAsync(TestData.GetTestSpecificRootPath(), PythonVersions.LatestAvailable3X, null, sm);
            _rdt = sm.GetService<IRunningDocumentTable>();
            _analyzer = sm.GetService<IPythonAnalyzer>();
        }

        private object GetX(Uri uri)
            => (_rdt.GetDocument(uri).GetAnyAnalysis().GlobalScope.Variables["x"].Value as IPythonConstant)?.Value;

        private void OnAnalysisRequested(string name, Action action)
            => _log
                .When(l => l.Log(System.Diagnostics.TraceEventType.Verbose, Arg.Is<string>(m => m.StartsWith($"Analysis of {name} ") && m.Contains(" queued."))))
                .Do(_ => action());

        // The analyzer sends diagnostics right before it reports that the file is analyzed.
        private void OnFileAnalyzed(Action<Uri> action)
            => _diagnostics
                .When(d => d.Replace(Arg.Any<Uri>(), Arg.Any<IEnumerable<DiagnosticsEntry>>(), DiagnosticSource.Linter))
                .Do(c => action(c.Arg<Uri>()));
    }
}
