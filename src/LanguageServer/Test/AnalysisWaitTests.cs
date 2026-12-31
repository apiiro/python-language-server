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
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Python.Analysis;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Core;
using Microsoft.Python.Core.Logging;
using Microsoft.Python.Core.Services;
using Microsoft.Python.LanguageServer.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Microsoft.Python.LanguageServer.Tests {
    [TestClass]
    public class AnalysisWaitTests {
        private const int TimeLimit = 2000;

        [DataRow(0, true, null, true, 0)]
        [DataRow(TimeLimit, true, null, true, 1)]
        [DataRow(0, false, null, true, 1)]
        [DataRow(0, true, 0, true, 0)]
        [DataRow(0, true, 0, false, 1)]
        [DataRow(0, false, 0, true, 0)]
        [DataRow(0, false, TimeLimit, true, 1)]
        [DataTestMethod, Priority(0)]
        public async Task WarningAboutIncompleteAnalysis(int fileDelay, bool isComplete, int? closedFileDelay, bool isCompleteLater, int warnings) {
            var analyzer = Substitute.For<IPythonAnalyzer>();
            analyzer.WaitForCompleteAnalysisAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(isComplete, isCompleteLater);
            var rdt = Substitute.For<IRunningDocumentTable>();
            var uri = new Uri("file:///file.py");
            var file = CreateDocument(fileDelay);
            rdt.GetDocument(uri).Returns(file);
            var log = Substitute.For<ILogger>();

            using (var services = new ServiceManager()) {
                services
                    .AddService(analyzer, typeof(IPythonAnalyzer))
                    .AddService(rdt, typeof(IRunningDocumentTable))
                    .AddService(log, typeof(ILogger));
                var wait = new AnalysisWait(services, TimeLimit);
                await wait.GetCompleteAnalysisAsync(uri, CancellationToken.None);
                if (closedFileDelay != null) {
                    await wait.ForDocumentsAsync(new[] { CreateDocument(closedFileDelay.Value) }, CancellationToken.None);
                    await wait.GetCompleteAnalysisAsync(uri, CancellationToken.None);
                }
                wait.LogIfIncomplete();
            }

            log.Received(warnings).Log(TraceEventType.Warning, Arg.Any<string>());
            // Only the first wait has the whole time.
            analyzer.Received(1).WaitForCompleteAnalysisAsync(Arg.Is<int>(t => t > TimeLimit / 2), true, Arg.Any<CancellationToken>()).DoNotWait();
            analyzer.Received(closedFileDelay == null ? 0 : 1).WaitForCompleteAnalysisAsync(Arg.Any<int>(), false, Arg.Any<CancellationToken>()).DoNotWait();
        }

        private static IDocument CreateDocument(int delay) {
            var document = Substitute.For<IDocument>();
            document.GetAnalysisAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async call => {
                await Task.Delay(Math.Min(delay, call.Arg<int>()));
                return (IDocumentAnalysis)null;
            });
            return document;
        }
    }
}
