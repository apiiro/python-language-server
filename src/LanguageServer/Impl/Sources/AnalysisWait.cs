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
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Python.Analysis;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Core;
using Microsoft.Python.Core.Logging;
using Microsoft.Python.LanguageServer.Documents;

namespace Microsoft.Python.LanguageServer.Sources {
    /// <summary>
    /// Waits of one request for the analysis. They share one limit, which includes only the time of the waits.
    /// </summary>
    internal sealed class AnalysisWait {
        private const int LateAnalysisTimeout = 1000;
        private const int TimerPrecision = 20;

        private readonly IServiceContainer _services;
        private readonly IPythonAnalyzer _analyzer;
        private readonly int _timeout;
        private readonly Stopwatch _elapsed = new Stopwatch();
        private bool _isComplete;
        private bool _documentsAreLate;

        public AnalysisWait(IServiceContainer services, int timeout) {
            _services = services;
            _analyzer = services.GetService<IPythonAnalyzer>();
            _timeout = timeout;
        }

        private int Remaining {
            get {
                var remaining = _timeout - (int)_elapsed.ElapsedMilliseconds;
                return remaining > TimerPrecision ? remaining : 0; // A timer can end a bit early.
            }
        }

        /// <summary>
        /// Waits until the analysis of all files is complete and returns the analysis of one of them.
        /// </summary>
        public async Task<IDocumentAnalysis> GetCompleteAnalysisAsync(Uri uri, CancellationToken cancellationToken) {
            _elapsed.Start();
            try {
                await Document.GetAnalysisAsync(uri, _services, Remaining, cancellationToken);
                // Files that import each other are analyzed twice. After the first time they can miss names that they get from each other.
                _isComplete = await _analyzer.WaitForCompleteAnalysisAsync(Remaining, cancellationToken);
                return await Document.GetAnalysisAsync(uri, _services, Remaining, cancellationToken);
            } finally {
                _elapsed.Stop();
            }
        }

        /// <summary>
        /// Waits until the given documents are analyzed. If the analysis of other files is late, it doesn't wait long.
        /// </summary>
        public async Task ForDocumentsAsync(IReadOnlyCollection<IDocument> documents, CancellationToken cancellationToken) {
            var timeout = _isComplete ? Remaining : Math.Min(Remaining, LateAnalysisTimeout);
            var end = _elapsed.ElapsedMilliseconds + timeout - TimerPrecision;
            _elapsed.Start();
            try {
                await Task.WhenAll(documents.Select(d => d.GetAnalysisAsync(timeout, cancellationToken)));
                _documentsAreLate = _elapsed.ElapsedMilliseconds >= end;
            } finally {
                _elapsed.Stop();
            }
        }

        public void LogIfIncomplete() {
            if (Remaining == 0 || !_isComplete || _documentsAreLate) {
                _services.GetService<ILogger>()?.Log(TraceEventType.Warning,
                    $"Analysis isn't complete in time. User files that aren't ready: {_analyzer.GetPendingUserFilesCount()}. This answer can miss references.");
            }
        }
    }
}
