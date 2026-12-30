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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Diagnostics;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Analysis.Modules;
using Microsoft.Python.Parsing.Tests;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using TestUtilities;

namespace Microsoft.Python.Analysis.Tests {
    [TestClass]
    public class AnalysisCompletionTests : AnalysisTestBase {
        private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(30);
        private readonly IDiagnosticsService _diagnostics = Substitute.For<IDiagnosticsService>();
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

        private async Task CreateServicesAsync() {
            var sm = CreateServiceManager();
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
