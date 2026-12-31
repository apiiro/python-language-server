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

                (await _analyzer.WaitForCompleteAnalysisAsync(100)).Should().BeFalse();
                var next = _analyzer.WaitForCompleteAnalysisAsync(AnalysisTimeoutInMS);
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

                using (var parsed = new ManualResetEventSlim()) {
                    var pause = i % 50 * 20; // Close the file at another moment each time.
                    var close = Task.Run(() => {
                        parsed.Wait();
                        Thread.SpinWait(pause);
                        _rdt.CloseDocument(closed);
                    });
                    var opened = _rdt.OpenDocument(TestData.GetTestSpecificUri($"opened{i}.py"), "x = 1\n");
                    opened.NewAst += (s, e) => parsed.Set();
                    await opened.GetAstAsync();
                    parsed.Set();
                    await close;
                }
                (await _analyzer.WaitForCompleteAnalysisAsync(3000)).Should().BeTrue($"file {i} is analyzed");
            }
        }

        private async Task CreateServicesAsync() {
            var sm = CreateServiceManager();
            _progressService.BeginProgress().Returns(_progress);
            sm.AddService(_progressService, typeof(IProgressService));
            sm.AddService(_diagnostics, typeof(IDiagnosticsService));
            await CreateServicesAsync(TestData.GetTestSpecificRootPath(), PythonVersions.LatestAvailable3X, null, sm);
            _rdt = sm.GetService<IRunningDocumentTable>();
            _analyzer = sm.GetService<IPythonAnalyzer>();
        }

        // The analyzer sends diagnostics right before it reports that the file is analyzed.
        private void OnFileAnalyzed(Action<Uri> action)
            => _diagnostics
                .When(d => d.Replace(Arg.Any<Uri>(), Arg.Any<IEnumerable<DiagnosticsEntry>>(), DiagnosticSource.Linter))
                .Do(c => action(c.Arg<Uri>()));
    }
}
