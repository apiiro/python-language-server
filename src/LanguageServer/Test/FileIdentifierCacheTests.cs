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
using FluentAssertions;
using Microsoft.Python.Core.IO;
using Microsoft.Python.LanguageServer.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Microsoft.Python.LanguageServer.Tests {
    [TestClass]
    public class FileIdentifierCacheTests {
        private const string FilePath = "/root/module.py";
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
            new FileIdentifierCache(_fileSystem).ContainsAll(FilePath, FileIdentifierCache.GetIdentifiers(name)).Should().Be(expected);
        }

        [TestMethod, Priority(0)]
        public void ReadsFileOnceUntilItChanges() {
            var cache = new FileIdentifierCache(_fileSystem);
            var x = FileIdentifierCache.GetIdentifiers("x");

            AddFile("y = 1");
            cache.ContainsAll(FilePath, x).Should().BeFalse();
            cache.ContainsAll(FilePath, x).Should().BeFalse();
            _fileSystem.Received(1).ReadAllText(FilePath);

            AddFile("x = 1", _lastWriteTime.AddSeconds(1));
            cache.ContainsAll(FilePath, x).Should().BeTrue();
            _fileSystem.Received(2).ReadAllText(FilePath);
        }

        [TestMethod, Priority(0)]
        public void UnreadableFileIsNotRetriedOnEverySearch() {
            _fileSystem.GetLastWriteTimeUtc(FilePath).Returns(_lastWriteTime);
            _fileSystem.ReadAllText(FilePath).Throws<IOException>();
            var cache = new FileIdentifierCache(_fileSystem);
            var x = FileIdentifierCache.GetIdentifiers("x");

            cache.ContainsAll(FilePath, x).Should().BeFalse();
            _fileSystem.ClearReceivedCalls();
            cache.ContainsAll(FilePath, x).Should().BeFalse();
            _fileSystem.DidNotReceive().ReadAllText(FilePath);
        }

        private void AddFile(string content, DateTime? lastWriteTime = null) {
            _fileSystem.GetLastWriteTimeUtc(FilePath).Returns(lastWriteTime ?? _lastWriteTime);
            _fileSystem.ReadAllText(FilePath).Returns(content);
        }
    }
}
