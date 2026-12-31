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
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Microsoft.Python.Core.IO;
using Microsoft.Python.LanguageServer.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Microsoft.Python.LanguageServer.Tests {
    [TestClass]
    public class FileIdentifierCacheTests {
        private static readonly string Root = Path.GetFullPath("/root");
        private static readonly string FilePath = Path.Combine(Root, "module.py");
        private readonly IFileSystem _fileSystem = Substitute.For<IFileSystem>();
        private readonly DateTime _lastWriteTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [DataTestMethod, Priority(0)]
        [DataRow("x = user", "user", true)]
        [DataRow("user", "user", true)]
        [DataRow("def f(a: 'user'): pass", "user", true)]
        [DataRow("f'{user}'", "user", true)]
        [DataRow("user_id = superuser", "user", false)]
        [DataRow("user1 = User", "user", false)]
        [DataRow("import package.module", "package.module", true)]
        [DataRow("from package import module", "package.module", true)]
        [DataRow("import package", "package.module", false)]
        [DataRow("\u0928\u092E\u0938\u094D\u0924\u0947 = 1", "\u0928\u092E\u0938\u094D\u0924\u0947", true)]
        [DataRow("na\u00EFve = 1", "na", false)]
        [DataRow("x = 1", "", false)]
        public void MatchesWholeIdentifiers(string content, string name, bool expected) {
            AddFile(content);
            HasFileWith(new FileIdentifierCache(_fileSystem), name).Should().Be(expected);
        }

        [TestMethod, Priority(0)]
        public void ReadsFileOnceUntilItChanges() {
            var cache = new FileIdentifierCache(_fileSystem, TimeSpan.Zero);

            AddFile("y = 1");
            HasFileWith(cache, "x").Should().BeFalse();
            HasFileWith(cache, "x").Should().BeFalse();
            _fileSystem.Received(1).ReadAllText(FilePath);

            AddFile("x = 1", _lastWriteTime.AddSeconds(1));
            HasFileWith(cache, "x").Should().BeTrue();
            _fileSystem.Received(2).ReadAllText(FilePath);
        }

        [TestMethod, Priority(0)]
        public void LooksForChangesOnceUntilReset() {
            var cache = new FileIdentifierCache(_fileSystem, TimeSpan.FromHours(1));

            AddFile("y = 1");
            HasFileWith(cache, "x").Should().BeFalse();

            AddFile("x = 1", _lastWriteTime.AddSeconds(1));
            HasFileWith(cache, "x").Should().BeFalse();
            cache.Reset();
            HasFileWith(cache, "x").Should().BeTrue();
            cache.GetPythonFiles(Path.GetFullPath("/other"), _ => false, CancellationToken.None).Should().BeEmpty();
        }

        [TestMethod, Priority(0)]
        public void LooksForChangesAgainAfterResetDuringSearch() {
            var cache = new FileIdentifierCache(_fileSystem, TimeSpan.FromHours(1));
            AddFile("y = 1");
            _fileSystem.GetLastWriteTimeUtc(FilePath).Returns(_lastWriteTime, _lastWriteTime.AddSeconds(1));
            _fileSystem.ReadAllText(FilePath).Returns(_ => {
                cache.Reset();
                return "y = 1";
            }, _ => "x = 1");

            HasFileWith(cache, "x").Should().BeFalse();
            HasFileWith(cache, "x").Should().BeTrue();
        }

        [TestMethod, Priority(0)]
        public void ExcludedFileIsNotRead() {
            AddFile("x = 1");
            new FileIdentifierCache(_fileSystem).GetPythonFiles(Root, f => f == FilePath, CancellationToken.None).Should().BeEmpty();
            _fileSystem.DidNotReceive().ReadAllText(FilePath);
        }

        [TestMethod, Priority(0)]
        public void CanceledSearchIsNotKept() {
            var cache = new FileIdentifierCache(_fileSystem, TimeSpan.FromHours(1));
            AddFile("x = 1");
            cache.Invoking(c => c.GetPythonFiles(Root, _ => false, new CancellationToken(true))).Should().Throw<OperationCanceledException>();
            HasFileWith(cache, "x").Should().BeTrue();
        }

        [TestMethod, Priority(0)]
        public void UnreadableFileIsNotRetriedOnEverySearch() {
            AddFile("x = 1");
            _fileSystem.ReadAllText(FilePath).Throws<IOException>();
            var cache = new FileIdentifierCache(_fileSystem, TimeSpan.Zero);

            HasFileWith(cache, "x").Should().BeFalse();
            _fileSystem.ClearReceivedCalls();
            HasFileWith(cache, "x").Should().BeFalse();
            _fileSystem.DidNotReceive().ReadAllText(FilePath);
        }

        private static bool HasFileWith(FileIdentifierCache cache, string name) =>
            cache.GetPythonFiles(Root, _ => false, CancellationToken.None).Any(f => f.ContainsAll(FileIdentifierCache.GetIdentifiers(name)));

        private void AddFile(string content, DateTime? lastWriteTime = null) {
            _fileSystem.GetFiles(Root, "*.py", SearchOption.AllDirectories).Returns(new[] { FilePath });
            _fileSystem.GetLastWriteTimeUtc(FilePath).Returns(lastWriteTime ?? _lastWriteTime);
            _fileSystem.ReadAllText(FilePath).Returns(content);
        }
    }
}
