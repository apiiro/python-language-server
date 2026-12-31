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
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Python.Analysis.Dependencies;
using Microsoft.Python.Analysis.Diagnostics;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Analysis.Linting;
using Microsoft.Python.Analysis.Modules;
using Microsoft.Python.Analysis.Types;
using Microsoft.Python.Core;
using Microsoft.Python.Core.Collections;
using Microsoft.Python.Core.Disposables;
using Microsoft.Python.Core.Logging;
using Microsoft.Python.Core.Services;
using Microsoft.Python.Parsing.Ast;

namespace Microsoft.Python.Analysis.Analyzer {
    public sealed class PythonAnalyzer : IPythonAnalyzer, IDisposable {
        private readonly IServiceContainer _services;
        private readonly IDependencyResolver<AnalysisModuleKey, PythonAnalyzerEntry> _dependencyResolver;
        private readonly Dictionary<AnalysisModuleKey, PythonAnalyzerEntry> _analysisEntries = new Dictionary<AnalysisModuleKey, PythonAnalyzerEntry>();
        private readonly DisposeToken _disposeToken = DisposeToken.Create<PythonAnalyzer>();
        private readonly object _syncObj = new object();
        // It changes inside of the lock, so those who wait for it continue on another thread.
        private readonly AsyncManualResetEvent _analysisCompleteEvent = new AsyncManualResetEvent(true);
        private readonly Action<Task> _startNextSession;
        private readonly ProgressReporter _progress;
        private readonly ILogger _log;
        private readonly int _maxTaskRunning = Environment.ProcessorCount;
        private int _version;
        private PythonAnalyzerSession _currentSession;
        private PythonAnalyzerSession _nextSession;
        private bool _forceGCOnNextSession;
        private Task _lateAnalysis; // Wait for its completion has run out.
        private int _removalVersion; // Version of the graph after the last removal of a module.

        public PythonAnalyzer(IServiceContainer services) {
            _services = services;
            _log = services.GetService<ILogger>();
            _dependencyResolver = new DependencyResolver<AnalysisModuleKey, PythonAnalyzerEntry>();
            _analysisCompleteEvent.Set();
            _startNextSession = StartNextSession;

            _progress = new ProgressReporter(services.GetService<IProgressService>());
        }

        public void Dispose() {
            _progress.Dispose();
            _disposeToken.TryMarkDisposed();
        }

        #region IPythonAnalyzer
        public Task WaitForCompleteAnalysisAsync(CancellationToken cancellationToken = default)
            => _analysisCompleteEvent.WaitAsync(cancellationToken);

        public async Task<bool> WaitForCompleteAnalysisAsync(int waitTime, bool isFullWait, CancellationToken cancellationToken) {
            var completion = _analysisCompleteEvent.WaitAsync();
            if (completion.IsCompleted || completion == Volatile.Read(ref _lateAnalysis)) {
                return completion.IsCompleted;
            }

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)) {
                await Task.WhenAny(completion, Task.Delay(waitTime, cts.Token));
                cts.Cancel();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (completion.IsCompleted) {
                return true;
            }

            if (isFullWait) {
                Volatile.Write(ref _lateAnalysis, completion);
            }

            return false;
        }

        public int GetPendingUserFilesCount() {
            var pending = _dependencyResolver.GetPendingValues().ToHashSet();
            lock (_syncObj) {
                return _analysisEntries.Values
                    .ExcludeDefault()
                    .Count(e => e.IsUserModule && (e.IsAnalysisPending || pending.Contains(e)));
            }
        }

        public async Task<IDocumentAnalysis> GetAnalysisAsync(IPythonModule module, int waitTime, CancellationToken cancellationToken) {
            var entry = GetOrCreateAnalysisEntry(module, out _);

            if (waitTime < 0 || Debugger.IsAttached) {
                return await GetAnalysisAsync(entry, default, cancellationToken);
            }

            using (var timeoutCts = new CancellationTokenSource(waitTime))
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken)) {
                var timeoutToken = timeoutCts.Token;
                return await GetAnalysisAsync(entry, timeoutToken, cts.Token);
            }
        }

        private async Task<IDocumentAnalysis> GetAnalysisAsync(PythonAnalyzerEntry entry, CancellationToken timeoutCt, CancellationToken cancellationToken) {
            while (!timeoutCt.IsCancellationRequested) {
                try {
                    var analysis = await entry.GetAnalysisAsync(cancellationToken);
                    lock (_syncObj) {
                        if (entry.AnalysisVersion == analysis.Version) {
                            return analysis;
                        }
                    }
                } catch (OperationCanceledException) when (timeoutCt.IsCancellationRequested) {
                    return entry.PreviousAnalysis;
                }
            }

            return entry.PreviousAnalysis;
        }

        public void InvalidateAnalysis(IPythonModule module) {
            lock (_syncObj) {
                var entry = GetOrCreateAnalysisEntry(module, out _);
                // The parse of the module starts before this call, so the analysis of its content can be requested, or even complete, already.
                if (entry.BufferVersion < ((IDocument)module).Version) {
                    entry.Invalidate(_version + 1);
                }

                if (entry.IsParsing) {
                    _analysisCompleteEvent.Reset();
                }
            }
        }

        public void RemoveAnalysis(IPythonModule module) {
            lock (_syncObj) {
                var key = new AnalysisModuleKey(module);
                _analysisEntries.Remove(key);
                _removalVersion = _dependencyResolver.Remove(key);
                // A file that is closed before it is parsed gets no session that reports the end.
                if (IsIdle() && GetPendingEntries().Length == 0) {
                    _analysisCompleteEvent.Set();
                }
            }
        }

        public void EnqueueDocumentForAnalysis(IPythonModule module, ImmutableArray<IPythonModule> analysisDependencies) {
            var key = new AnalysisModuleKey(module);
            PythonAnalyzerEntry entry;
            int version;
            lock (_syncObj) {
                if (!_analysisEntries.TryGetValue(key, out entry)) {
                    return;
                }
                version = _version + 1;
            }

            var invalidate = entry.Invalidate(analysisDependencies, version, out var dependencies);
            if (invalidate) {
                AnalyzeDocument(key, entry, dependencies);
            }
        }

        public void EnqueueDocumentForAnalysis(IPythonModule module, PythonAst ast, int bufferVersion) {
            PythonAnalyzerEntry entry;
            AnalysisModuleKey key;
            int version;

            lock (_syncObj) {
                entry = GetOrCreateAnalysisEntry(module, out key);
                version = _version + 1;
                if (entry.BufferVersion >= bufferVersion) {
                    return;
                }
                // It is possible that parsing request for the library has been started when document is open,
                // but it is closed at the moment of analysis and then become open again.
                // In this case, we still need to analyze the document, but using correct entry.
                var nonUserAsDocumentKey = key.GetNonUserAsDocumentKey();
                if (entry.PreviousAnalysis is LibraryAnalysis && _analysisEntries.TryGetValue(nonUserAsDocumentKey, out var documentEntry)) {
                    key = nonUserAsDocumentKey;
                    entry = documentEntry;
                }
            }

            var invalidate = entry.Invalidate(module, ast, bufferVersion, version, out var dependencies);
            if (invalidate) {
                AnalyzeDocument(key, entry, dependencies, bufferVersion);
            }
        }

        public IReadOnlyList<DiagnosticsEntry> LintModule(IPythonModule module) {
            if (module.ModuleType != ModuleType.User) {
                return Array.Empty<DiagnosticsEntry>();
            }

            // Linter always runs no matter of the option since it looks up variables
            // which also enumerates and updates variable references for find all
            // references and rename operations.
            var result = new LinterAggregator().Lint(module, _services);

            var optionsProvider = _services.GetService<IAnalysisOptionsProvider>();
            return optionsProvider?.Options?.LintingEnabled == false ? Array.Empty<DiagnosticsEntry>() : result;
        }

        public async Task ResetAnalyzer() {
            var interpreter = _services.GetService<IPythonInterpreter>();
            var builtins = interpreter.ModuleResolution.BuiltinsModule;
            builtins.SetAst(builtins.Analysis.Ast);

            await interpreter.TypeshedResolution.ReloadAsync();
            await interpreter.ModuleResolution.ReloadAsync();

            lock (_syncObj) {
                _forceGCOnNextSession = true;

                _analysisEntries.Split(kvp => kvp.Value.Module is IBuiltinsPythonModule, out var entriesToPreserve, out var entriesToRemove);
                _analysisEntries.Clear();
                foreach (var (key, entry) in entriesToPreserve) {
                    _analysisEntries.Add(key, entry);
                }

                _dependencyResolver.RemoveKeys(entriesToRemove.Select(e => e.Key));
            }

            _services.GetService<IRunningDocumentTable>().ReloadAll();
        }

        public IReadOnlyList<IPythonModule> LoadedModules {
            get {
                lock (_syncObj) {
                    return _analysisEntries.Values.ExcludeDefault().Select(v => v.Module).ExcludeDefault().ToArray();
                }
            }
        }

        public event EventHandler<AnalysisCompleteEventArgs> AnalysisComplete;
        #endregion

        internal async Task<bool> RaiseAnalysisCompleteAsync(int moduleCount, double msElapsed) {
            // Attempt to see if within reasonable time new session starts
            // This is a workaround since there may still be concurrency issues
            // When module analysis session gets canceled and module never re-queued.
            // We don't want to prevent event from firing when this [rarely] happens.
            var attempts = 20;
            while (true) {
                lock (_syncObj) {
                    // Check sessions first. If modules import each other, all of them are analyzed after the first pass, but the session isn't over.
                    if (!IsIdle()) {
                        return false; // There are active or pending sessions.
                    }

                    var pending = GetPendingEntries();
                    if (pending.Any(e => e.IsParsing)) {
                        attempts = 20; // A parse can take longer, and then a new session starts.
                    } else if (pending.Length == 0 || attempts-- == 0) {
                        foreach (var entry in pending) {
                            entry.IsSkipped = true; // Some modules are never analyzed. Don't wait for them again.
                        }

                        _analysisCompleteEvent.Set();
                        break;
                    }
                }

                await Task.Delay(20);
            }

            AnalysisComplete?.Invoke(this, new AnalysisCompleteEventArgs(moduleCount, msElapsed));
            return true;
        }

        /// <summary>
        /// Checks that no session is active or pending. A request increases the version before it creates its session.
        /// </summary>
        private bool IsIdle()
            => _nextSession == null && _currentSession?.IsCompleted != false && (_currentSession?.Version ?? 0) == _version;

        private PythonAnalyzerEntry[] GetPendingEntries()
            => _analysisEntries.Values.ExcludeDefault().Where(e => e.IsParsing || e.NotAnalyzed && !e.IsSkipped).ToArray();

        private void AnalyzeDocument(in AnalysisModuleKey key, in PythonAnalyzerEntry entry, in ImmutableArray<AnalysisModuleKey> dependencies, int bufferVersion = -1) {
            ActivityTracker.StartTracking();
            _log?.Log(TraceEventType.Verbose, $"Analysis of {entry.Module.Name} ({entry.Module.ModuleType}) queued. Dependencies: {string.Join(", ", dependencies.Select(d => d.IsTypeshed ? $"{d.Name} (stub)" : d.Name))}");

            var graphVersion = _dependencyResolver.ChangeValue(key, entry, entry.IsUserOrBuiltin, dependencies);

            lock (_syncObj) {
                entry.RequestedVersion = Math.Max(entry.RequestedVersion, bufferVersion);
                if (_version >= graphVersion) {
                    return;
                }

                _version = graphVersion;
                _analysisCompleteEvent.Reset();
                _currentSession?.Cancel();
            }

            if (TryCreateSession(graphVersion, entry, out var session)) {
                session.Start(true);
            }
        }

        private bool TryCreateSession(in int graphVersion, in PythonAnalyzerEntry entry, out PythonAnalyzerSession session) {
            var analyzeUserModuleOutOfOrder = false;
            lock (_syncObj) {
                if (_currentSession != null) {
                    if (_currentSession.Version > graphVersion || _nextSession != null && _nextSession.Version > graphVersion) {
                        session = null;
                        return false;
                    }

                    analyzeUserModuleOutOfOrder = !_currentSession.IsCompleted && entry.IsUserModule && _currentSession.AffectedEntriesCount >= _maxTaskRunning;
                    if (_version > graphVersion && analyzeUserModuleOutOfOrder) {
                        session = CreateSession(null, entry);
                        return true;
                    }
                }
            }

            if (!TryCreateWalker(graphVersion, out var walker)) {
                session = null;
                return false;
            }

            LoadMissingDocuments(entry.Module.Interpreter, walker);

            lock (_syncObj) {
                if (_currentSession == null) {
                    _currentSession = session = CreateSession(walker, null);
                    return true;
                }

                if (_version > walker.Version && (!_currentSession.IsCompleted || walker.AffectedValues.GetCount(e => e.NotAnalyzed) < _maxTaskRunning)) {
                    session = null;
                    return false;
                }

                if (_currentSession.IsCompleted) {
                    _currentSession = session = CreateSession(walker, null);
                    if (_nextSession?.Version < session.Version) {
                        _nextSession = null; // The new session includes its files.
                    }

                    return true;
                }

                _nextSession = session = CreateSession(walker, analyzeUserModuleOutOfOrder ? entry : null);
                return analyzeUserModuleOutOfOrder;
            }
        }

        private bool TryCreateWalker(int version, out IDependencyChainWalker<AnalysisModuleKey, PythonAnalyzerEntry> walker) {
            while (!_dependencyResolver.TryCreateWalker(version, 2, out walker)) {
                lock (_syncObj) {
                    // The graph has changed. A loaded or changed module sends its own request, but nothing follows a removal.
                    if (_version > version || _removalVersion <= version) {
                        return false;
                    }

                    _version = version = _removalVersion;
                }
            }

            return true;
        }

        private void StartNextSession(Task task) {
            if (task.IsFaulted && task.Exception != null) {
                var exception = task.Exception.InnerException;
                ExceptionDispatchInfo.Capture(exception).Throw();
            }

            PythonAnalyzerSession session;
            lock (_syncObj) {
                // A newer session can be active already. It starts the next one when it ends.
                if (_nextSession == null || !_currentSession.IsCompleted) {
                    return;
                }

                _currentSession = session = _nextSession;
                _nextSession = null;
            }

            session.Start(false);
        }

        private PythonAnalyzerSession CreateSession(in IDependencyChainWalker<AnalysisModuleKey, PythonAnalyzerEntry> walker, in PythonAnalyzerEntry entry) {
            bool forceGC;
            lock (_syncObj) {
                forceGC = _forceGCOnNextSession;
                _forceGCOnNextSession = false;
            }

            return new PythonAnalyzerSession(_services, _progress, _startNextSession, _disposeToken.CancellationToken, walker, walker?.Version ?? _version, entry, forceGC: forceGC);
        }

        private void LoadMissingDocuments(IPythonInterpreter interpreter, IDependencyChainWalker<AnalysisModuleKey, PythonAnalyzerEntry> walker) {
            foreach (var key in walker.MissingKeys.ToArray()) {
                lock (_syncObj) {
                    if (_analysisEntries.TryGetValue(key, out _)) {
                        walker.MissingKeys = walker.MissingKeys.Remove(key);
                        continue;
                    }
                }

                var (moduleName, _, isTypeshed) = key;
                var moduleResolution = isTypeshed ? interpreter.TypeshedResolution : interpreter.ModuleResolution;

                var module = moduleResolution.GetOrLoadModule(moduleName);
                if (module != null && module.ModuleType != ModuleType.Unresolved) {
                    var entry = GetOrCreateAnalysisEntry(module, out _);
                    if (module.ModuleType == ModuleType.Specialized) {
                        walker.MissingKeys = walker.MissingKeys.Remove(key);
                    } else {
                        _dependencyResolver.TryAddValue(key, entry, entry.IsUserModule, ImmutableArray<AnalysisModuleKey>.Empty);
                    }
                }
            }
        }

        private PythonAnalyzerEntry GetOrCreateAnalysisEntry(IPythonModule module, out AnalysisModuleKey key) {
            key = new AnalysisModuleKey(module);
            return GetOrCreateAnalysisEntry(module, key);
        }

        private PythonAnalyzerEntry GetOrCreateAnalysisEntry(IPythonModule module, AnalysisModuleKey key) {
            lock (_syncObj) {
                if (_analysisEntries.TryGetValue(key, out var entry)) {
                    return entry;
                }

                var emptyAnalysis = new EmptyAnalysis(_services, (IDocument)module);
                entry = new PythonAnalyzerEntry(emptyAnalysis);
                _analysisEntries[key] = entry;
                _analysisCompleteEvent.Reset();
                return entry;
            }
        }
    }
}
