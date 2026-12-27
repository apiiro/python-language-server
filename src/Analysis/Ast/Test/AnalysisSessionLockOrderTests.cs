using System;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Core;
using Microsoft.Python.Core.Services;
using Microsoft.Python.Parsing.Tests;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TestUtilities;

namespace Microsoft.Python.Analysis.Tests {
    [TestClass]
    public class AnalysisSessionLockOrderTests : AnalysisTestBase {
        private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(30);
        private const int BigFunctions = 800;

        public TestContext TestContext { get; set; }

        [TestInitialize]
        public void TestInitialize()
            => TestEnvironmentImpl.TestInitialize($"{TestContext.FullyQualifiedTestClassName}.{TestContext.TestName}");

        [TestCleanup]
        public void Cleanup() => TestEnvironmentImpl.TestCleanup();

        // A document change that cancels the current session while that session's last task
        // is ending must not deadlock the analyzer lock against the session lock.
        [TestMethod, Priority(0)]
        public async Task DocumentChangeAsSessionEndsDoesNotDeadlock() {
            var progress = new PausingProgressService();
            var sm = CreateServiceManager();
            sm.AddService(progress);
            await CreateServicesAsync(TestData.GetTestSpecificRootPath(), PythonVersions.LatestAvailable3X, null, sm);

            var rdt = sm.GetService<IRunningDocumentTable>();
            var analyzer = sm.GetService<IPythonAnalyzer>();
            var analyzerLock = typeof(PythonAnalyzer)
                .GetField("_syncObj", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(analyzer);

            var big = Enumerable.Range(0, 3)
                .Select(i => rdt.OpenDocument(TestData.GetTestSpecificUri($"big{i}.py"), Module(0, BigFunctions)))
                .ToArray();
            var small = Enumerable.Range(0, 2)
                .Select(i => rdt.OpenDocument(TestData.GetTestSpecificUri($"small{i}.py"), Module(0, 2)))
                .ToArray();
            var trigger = rdt.OpenDocument(TestData.GetTestSpecificUri("trigger.py"), "x = 0\n");
            await CompletesAsync(analyzer.WaitForCompleteAnalysisAsync(), analyzerLock, "Initial analysis");

            var windows = 0;
            for (var round = 1; round <= 10; round++) {
                var text = $"x = {round}\n";
                progress.ArmOnce(() => {
                    Task.Run(() => trigger.Update(new[] { DocumentChange.ReplaceAll(text) })).DoNotWait();
                    if (WaitUntilHeldByAnotherThread(analyzerLock, TimeSpan.FromSeconds(5))) {
                        Interlocked.Increment(ref windows);
                    }
                });

                foreach (var b in big) {
                    b.Update(new[] { DocumentChange.ReplaceAll(Module(round, BigFunctions)) });
                }
                foreach (var s in small) {
                    s.Update(new[] { DocumentChange.ReplaceAll(Module(round, 2)) });
                }

                foreach (var doc in big.Concat(small)) {
                    await CompletesAsync(doc.GetAnalysisAsync(Timeout.Infinite), analyzerLock, $"Round {round}: analysis of {doc.Name}");
                }
                if (progress.Fired > 0) {
                    await CompletesAsync(trigger.GetAnalysisAsync(Timeout.Infinite), analyzerLock, $"Round {round}: analysis of {trigger.Name}");
                }
                await CompletesAsync(analyzer.WaitForCompleteAnalysisAsync(), analyzerLock, $"Round {round}: complete analysis");
            }

            TestContext.WriteLine($"Sessions ended with a document change: {progress.Fired}. The change held the analyzer lock in {windows} of them.");
            progress.Fired.Should().BeGreaterThan(0, $"the test must change a document while a session ends (progress begun {progress.Begun}, ended {progress.Ended})");
            windows.Should().BeGreaterThan(0, $"the document change must hold the analyzer lock while a session ends in at least one of {progress.Fired} rounds");
        }

        private static string Module(int round, int functions) {
            var sb = new StringBuilder();
            sb.AppendLine($"ROUND = {round}");
            sb.AppendLine("def f0(a, b):");
            sb.AppendLine("    return a");
            for (var i = 1; i < functions; i++) {
                sb.AppendLine($"def f{i}(a, b):");
                sb.AppendLine("    c = a + b");
                sb.AppendLine("    return [c, str(c), {'k': c}, ROUND]");
            }
            return sb.ToString();
        }

        private static async Task CompletesAsync(Task task, object analyzerLock, string what) {
            if (await Task.WhenAny(task, Task.Delay(CompletionTimeout)) == task) {
                await task;
                return;
            }
            var lockFree = Monitor.TryEnter(analyzerLock, TimeSpan.FromSeconds(1));
            if (lockFree) {
                Monitor.Exit(analyzerLock);
            }
            Assert.Fail($"{what} did not complete within {CompletionTimeout.TotalSeconds} s. Analyzer lock free: {lockFree}.");
        }

        // True once another thread has held the lock for 100 ms in a row; false on timeout.
        private static bool WaitUntilHeldByAnotherThread(object lockObject, TimeSpan timeout) {
            var deadline = DateTime.UtcNow + timeout;
            var heldSince = default(DateTime?);
            while (DateTime.UtcNow < deadline) {
                if (Monitor.TryEnter(lockObject)) {
                    Monitor.Exit(lockObject);
                    heldSince = null;
                } else {
                    if (heldSince == null) {
                        heldSince = DateTime.UtcNow;
                    }
                    if (DateTime.UtcNow - heldSince.Value >= TimeSpan.FromMilliseconds(100)) {
                        return true;
                    }
                }
                Thread.Sleep(2);
            }
            return false;
        }

        private sealed class PausingProgressService : IProgressService {
            private Action _onEnd;
            private int _fired;
            private int _begun;
            private int _ended;

            public int Fired => Volatile.Read(ref _fired);
            public int Begun => Volatile.Read(ref _begun);
            public int Ended => Volatile.Read(ref _ended);

            public void ArmOnce(Action onEnd) => Volatile.Write(ref _onEnd, onEnd);

            public IProgress BeginProgress() {
                Interlocked.Increment(ref _begun);
                return new Progress(this);
            }

            private sealed class Progress : IProgress {
                private readonly PausingProgressService _service;

                public Progress(PausingProgressService service) {
                    _service = service;
                }

                public Task Report(string message) => Task.CompletedTask;

                // The analyzer ends its progress from inside the session lock.
                public void Dispose() {
                    Interlocked.Increment(ref _service._ended);
                    var onEnd = Interlocked.Exchange(ref _service._onEnd, null);
                    if (onEnd != null) {
                        Interlocked.Increment(ref _service._fired);
                        onEnd();
                    }
                }
            }
        }
    }
}
