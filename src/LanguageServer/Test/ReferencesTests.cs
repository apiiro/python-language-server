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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Diagnostics;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Core.IO;
using Microsoft.Python.Core.Logging;
using Microsoft.Python.Core.Text;
using Microsoft.Python.LanguageServer.Sources;
using Microsoft.Python.LanguageServer.Tests.FluentAssertions;
using Microsoft.Python.Parsing.Tests;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using TestUtilities;
using Stopwatch = System.Diagnostics.Stopwatch;
using TraceEventType = System.Diagnostics.TraceEventType;

namespace Microsoft.Python.LanguageServer.Tests {
    [TestClass]
    public class ReferencesTests : LanguageServerTestBase {
        public TestContext TestContext { get; set; }

        [TestInitialize]
        public void TestInitialize()
            => TestEnvironmentImpl.TestInitialize($"{TestContext.FullyQualifiedTestClassName}.{TestContext.TestName}");

        [TestCleanup]
        public void Cleanup() => TestEnvironmentImpl.TestCleanup();


        [TestMethod, Priority(0)]
        public async Task SingleFile() {
            const string code = @"
x = 1

def func(x):
    return x

y = func(x)
x = 2
";
            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(8, 1), ReferenceSearchOptions.All);

            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(1, 0, 1, 1);
            refs[1].range.Should().Be(6, 9, 6, 10);
            refs[2].range.Should().Be(7, 0, 7, 1);
        }

        [TestMethod, Priority(0)]
        public async Task FindAllReferences_MultipleOpenFiles() {
            const string code1 = @"
x = 1

def func(x):
    return x

class cls:
    f = 3

c = cls()
y = func(x)
x = 2
";

            var code2 = @"
from module1 import x, c
y = x,
f = c.f";

            var code3 = @"
from package import module2 as m
from package.module2 import x
a = m.x
b = m.y
c = x";

            var uri1 = await TestData.CreateTestSpecificFileAsync("module1.py", code1);
            var uri2 = await TestData.CreateTestSpecificFileAsync(Path.Combine("package", "module2.py"), code2);
            var uri3 = await TestData.CreateTestSpecificFileAsync("module3.py", code3);

            await CreateServicesAsync(PythonVersions.LatestAvailable3X);

            var rdt = Services.GetService<IRunningDocumentTable>();
            var doc1 = rdt.OpenDocument(uri1, code1);
            var doc2 = rdt.OpenDocument(uri2, code2);
            var doc3 = rdt.OpenDocument(uri3, code3);

            await doc1.GetAnalysisAsync();
            await doc2.GetAnalysisAsync();
            await doc3.GetAnalysisAsync();

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(uri1, new SourceLocation(11, 10), ReferenceSearchOptions.All);

            refs.Should().HaveCount(8);

            refs[0].range.Should().Be(1, 0, 1, 1);
            refs[0].uri.Should().Be(uri1);
            refs[1].range.Should().Be(10, 9, 10, 10);
            refs[1].uri.Should().Be(uri1);
            refs[2].range.Should().Be(11, 0, 11, 1);
            refs[2].uri.Should().Be(uri1);

            refs[3].range.Should().Be(2, 28, 2, 29);
            refs[3].uri.Should().Be(uri3);
            refs[4].range.Should().Be(3, 6, 3, 7);
            refs[4].uri.Should().Be(uri3);
            refs[5].range.Should().Be(5, 4, 5, 5);
            refs[5].uri.Should().Be(uri3);

            refs[6].range.Should().Be(1, 20, 1, 21);
            refs[6].uri.Should().Be(uri2);
            refs[7].range.Should().Be(2, 4, 2, 5);
            refs[7].uri.Should().Be(uri2);

            refs = await rs.FindAllReferencesAsync(uri1, new SourceLocation(8, 5), ReferenceSearchOptions.All);
            refs.Should().HaveCount(2);

            refs[0].range.Should().Be(7, 4, 7, 5);
            refs[0].uri.Should().Be(uri1);
            refs[1].range.Should().Be(3, 6, 3, 7);
            refs[1].uri.Should().Be(uri2);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFiles() {
            const string code = @"
x = 1

def func(x):
    return x

y = func(x)
x = 2
";
            const string mod2Code = @"
from module import x
y = x
";
            const string mod3Code = @"
from module import x
y = x
";
            var uri2 = await TestData.CreateTestSpecificFileAsync("module2.py", mod2Code);
            var uri3 = await TestData.CreateTestSpecificFileAsync("module3.py", mod3Code);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 10), ReferenceSearchOptions.All);

            refs.Should().HaveCount(7);

            refs[0].range.Should().Be(1, 0, 1, 1);
            refs[0].uri.Should().Be(analysis.Document.Uri);
            refs[1].range.Should().Be(6, 9, 6, 10);
            refs[1].uri.Should().Be(analysis.Document.Uri);
            refs[2].range.Should().Be(7, 0, 7, 1);
            refs[2].uri.Should().Be(analysis.Document.Uri);

            refs[3].range.Should().Be(1, 19, 1, 20);
            refs[3].uri.Should().Be(uri2);
            refs[4].range.Should().Be(2, 4, 2, 5);
            refs[4].uri.Should().Be(uri2);

            refs[5].range.Should().Be(1, 19, 1, 20);
            refs[5].uri.Should().Be(uri3);
            refs[6].range.Should().Be(2, 4, 2, 5);
            refs[6].uri.Should().Be(uri3);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFileOverMaxSizeIsNotSearched() {
            const string code = @"
x = 1
y = x
";
            const string smallCode = @"
from module import x
y = x
";
            var largeCode = smallCode + new string('#', 1000) + Environment.NewLine;
            var smallUri = await TestData.CreateTestSpecificFileAsync("module2.py", smallCode);
            var largeUri = await TestData.CreateTestSpecificFileAsync("module3.py", largeCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services, maxCandidateFileSize: 500);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 5), ReferenceSearchOptions.All);

            refs.Should().Contain(r => r.uri == smallUri);
            refs.Should().NotContain(r => r.uri == largeUri);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFileWithNameInsideLongerWordIsNotLoaded() {
            const string code = @"
x = 1
y = x
";
            const string referencingCode = @"
from module import x
y = x
";
            var referencingUri = await TestData.CreateTestSpecificFileAsync("module2.py", referencingCode);
            var unrelatedUri = await TestData.CreateTestSpecificFileAsync("module3.py", "xylophone = 1");

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 5), ReferenceSearchOptions.All);

            refs.Should().Contain(r => r.uri == referencingUri);
            Services.GetService<IRunningDocumentTable>().GetDocument(unrelatedUri).Should().BeNull();
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFileIsSearchedAgainAfterItChanged() {
            const string code = @"
x = 1
y = x
";
            const string referencingCode = @"
from module import x
y = x
";
            var changedUri = await TestData.CreateTestSpecificFileAsync("module2.py", "z = 1");

            var analysis = await GetAnalysisAsync(code);
            var fileIdentifiers = new FileIdentifierCache(Services.GetService<IFileSystem>(), TimeSpan.FromHours(1));
            var rs = new ReferenceSource(Services, fileIdentifiers: fileIdentifiers);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 5), ReferenceSearchOptions.All);
            refs.Should().NotContain(r => r.uri == changedUri);

            File.WriteAllText(changedUri.LocalPath, referencingCode);
            File.SetLastWriteTimeUtc(changedUri.LocalPath, DateTime.UtcNow.AddSeconds(5));
            refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 5), ReferenceSearchOptions.All);
            refs.Should().NotContain(r => r.uri == changedUri);

            fileIdentifiers.Reset();
            refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 5), ReferenceSearchOptions.All);
            refs.Should().Contain(r => r.uri == changedUri);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFileDeletedAfterItWasReadIsSkipped() {
            const string code = @"
x = 1
y = x
";
            var deletedUri = await TestData.CreateTestSpecificFileAsync("module2.py", "x = 1");

            var analysis = await GetAnalysisAsync(code);
            var fileIdentifiers = new FileIdentifierCache(Services.GetService<IFileSystem>(), TimeSpan.FromHours(1));
            var rs = new ReferenceSource(Services, fileIdentifiers: fileIdentifiers);
            await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 1), ReferenceSearchOptions.All);

            File.Delete(deletedUri.LocalPath);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 5), ReferenceSearchOptions.All);
            refs.Select(r => r.uri).Distinct().Should().Equal(analysis.Document.Uri);
        }

        [TestMethod, Priority(0)]
        public async Task NestedClosedFiles() {
            const string code = @"
x = 1

def func(x):
    return x

y = func(x)
x = 2
";
            const string mod2Code = @"
from module import x
y = x
";
            const string mod3Code = @"
from module2 import x
y = x
";
            var uri2 = await TestData.CreateTestSpecificFileAsync("module2.py", mod2Code);
            var uri3 = await TestData.CreateTestSpecificFileAsync("module3.py", mod3Code);

            var analysis = await GetAnalysisAsync(code);

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 10), ReferenceSearchOptions.All);

            refs.Should().HaveCount(7);

            refs[0].range.Should().Be(1, 0, 1, 1);
            refs[0].uri.Should().Be(analysis.Document.Uri);
            refs[1].range.Should().Be(6, 9, 6, 10);
            refs[1].uri.Should().Be(analysis.Document.Uri);
            refs[2].range.Should().Be(7, 0, 7, 1);
            refs[2].uri.Should().Be(analysis.Document.Uri);

            refs[3].range.Should().Be(1, 19, 1, 20);
            refs[3].uri.Should().Be(uri2);
            refs[4].range.Should().Be(2, 4, 2, 5);
            refs[4].uri.Should().Be(uri2);

            refs[5].range.Should().Be(1, 20, 1, 21);
            refs[5].uri.Should().Be(uri3);
            refs[6].range.Should().Be(2, 4, 2, 5);
            refs[6].uri.Should().Be(uri3);
        }

        [TestMethod, Priority(0)]
        public async Task FilesThatImportEachOther() {
            const string usersCode = @"
from orders import Order

class User:
    def last_order(self) -> Order:
        return Order()
";
            const string ordersCode = @"
from users import User

class Order:
    def owner(self) -> User:
        return User()
";
            var usersUri = await TestData.CreateTestSpecificFileAsync("users.py", usersCode);
            var ordersUri = await TestData.CreateTestSpecificFileAsync("orders.py", ordersCode);

            await GetAnalysisAsync("from orders import Order");
            var rs = new ReferenceSource(Services);

            var userRefs = await rs.FindAllReferencesAsync(usersUri, new SourceLocation(4, 7), ReferenceSearchOptions.All);
            userRefs.Where(r => r.uri == ordersUri).Select(r => r.range.start.line).Should().Equal(1, 4, 5);

            var orderRefs = await rs.FindAllReferencesAsync(ordersUri, new SourceLocation(4, 7), ReferenceSearchOptions.All);
            orderRefs.Where(r => r.uri == usersUri).Select(r => r.range.start.line).Should().Equal(1, 4, 5);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFilesThatImportEachOther() {
            const string code = @"
class User:
    pass

class Order:
    pass
";
            // Each file gets one of the classes through the other file, so one of them misses a class until the loop is analyzed again.
            var functions = string.Concat(Enumerable.Range(0, 500).Select(i => $"def f{i}(a, b):\n    return a + b\n"));
            var usersCode = "from module import Order\nfrom orders import User\n" + functions + "def owner(order: Order) -> User:\n    return User()\n";
            var ordersCode = "from module import User\nfrom users import Order\n" + functions + "def last(user: User) -> Order:\n    return Order()\n";
            var usersUri = await TestData.CreateTestSpecificFileAsync("users.py", usersCode);
            var ordersUri = await TestData.CreateTestSpecificFileAsync("orders.py", ordersCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var userRefs = rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(2, 7), ReferenceSearchOptions.All);
            var orderRefs = rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(5, 7), ReferenceSearchOptions.All);
            await Task.WhenAll(userRefs, orderRefs);

            userRefs.Result.Where(r => r.uri == usersUri).Select(r => r.range.start.line).Should().Equal(1, 1002, 1003);
            orderRefs.Result.Where(r => r.uri == ordersUri).Select(r => r.range.start.line).Should().Equal(1, 1002, 1003);
        }

        [TestMethod, Priority(0)]
        public async Task OpenedFileInImportLoop() {
            var functions = string.Concat(Enumerable.Range(0, 500).Select(i => $"def f{i}(a, b):\n    return a + b\n"));
            var usersCode = "from orders import Order\nclass User:\n    pass\n" + functions + "def last(user: User) -> Order:\n    return Order()\n";
            var ordersCode = "from users import User\nclass Order:\n    pass\n" + functions + "def owner(order: Order) -> User:\n    return User()\n";
            var usersUri = await TestData.CreateTestSpecificFileAsync("users.py", usersCode);
            var ordersUri = await TestData.CreateTestSpecificFileAsync("orders.py", ordersCode);

            await CreateServicesAsync(PythonVersions.LatestAvailable3X, TestData.GetDefaultModulePath());
            Services.GetService<IRunningDocumentTable>().OpenDocument(usersUri, usersCode);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(usersUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == ordersUri).Select(r => r.range.start.line).Should().Equal(0, 1003, 1004);
        }

        [TestMethod, Priority(0)]
        public async Task AllWaitsOfRequestShareTimeLimit() {
            const int timeLimit = 2000;
            const string code = "class User:\n    pass\nuser = User()\n";
            await TestData.CreateTestSpecificFileAsync("last.py", "from module import User\ndef last(user: User):\n    pass\n");
            var (diagnostics, _) = await CreateServicesWithSubstitutesAsync();
            var module = Services.GetService<IRunningDocumentTable>().OpenDocument(TestData.GetDefaultModuleUri(), code);
            await GetDocumentAnalysisAsync(module);

            using (var resume = new ManualResetEventSlim()) {
                // The open file is analyzed again and this doesn't end, so the closed file isn't analyzed either.
                PauseAnalysis(diagnostics, module.Uri, resume);
                module.Update(new[] { DocumentChange.ReplaceAll(code + "\n") });

                var rs = new ReferenceSource(Services, analysisTimeout: timeLimit);
                var elapsed = Stopwatch.StartNew();
                var refs = await rs.FindAllReferencesAsync(module.Uri, new SourceLocation(1, 7), ReferenceSearchOptions.All);
                elapsed.ElapsedMilliseconds.Should().BeInRange(timeLimit - 100, timeLimit * 3 / 2);
                refs.Select(r => (r.uri, r.range.start.line)).Should().Equal((module.Uri, 0), (module.Uri, 2));

                resume.Set();
                await Services.GetService<IPythonAnalyzer>().WaitForCompleteAnalysisAsync();
            }
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFilesThatAreNotReadyInTime() {
            const int timeLimit = 3000;
            const string code = "class User:\n    pass\nclass Order:\n    pass\n";
            var usersUri = await TestData.CreateTestSpecificFileAsync("users.py", "from module import User\nuser = User()\n");
            var ordersUri = await TestData.CreateTestSpecificFileAsync("orders.py", "from module import Order\norder = Order()\n");
            var (diagnostics, log) = await CreateServicesWithSubstitutesAsync();
            var module = Services.GetService<IRunningDocumentTable>().OpenDocument(TestData.GetDefaultModuleUri(), code);
            await GetDocumentAnalysisAsync(module);

            using (var resume = new ManualResetEventSlim()) {
                PauseAnalysis(diagnostics, usersUri, resume);
                PauseAnalysis(diagnostics, ordersUri, resume);
                var rs = new ReferenceSource(Services, analysisTimeout: timeLimit);
                await rs.FindAllReferencesAsync(module.Uri, new SourceLocation(1, 7), ReferenceSearchOptions.All);
                log.Received(1).Log(TraceEventType.Warning, Arg.Is<string>(m => m.Contains("User files that aren't ready: 1.")));

                // The analysis started in the middle of the first request, so the next one waits for it with its full time.
                var elapsed = Stopwatch.StartNew();
                await rs.FindAllReferencesAsync(module.Uri, new SourceLocation(1, 7), ReferenceSearchOptions.All);
                log.Received(2).Log(TraceEventType.Warning, Arg.Is<string>(m => m.Contains("User files that aren't ready: 1.")));
                elapsed.ElapsedMilliseconds.Should().BeGreaterThan(timeLimit - 100);

                // Now the analysis is late, so the next request doesn't wait long, even for a file that it loads.
                elapsed.Restart();
                await rs.FindAllReferencesAsync(module.Uri, new SourceLocation(3, 7), ReferenceSearchOptions.All);
                log.Received(1).Log(TraceEventType.Warning, Arg.Is<string>(m => m.Contains("User files that aren't ready: 2.")));
                elapsed.ElapsedMilliseconds.Should().BeLessThan(timeLimit * 2 / 3);

                resume.Set();
                await Services.GetService<IPythonAnalyzer>().WaitForCompleteAnalysisAsync();
                var refs = await rs.FindAllReferencesAsync(module.Uri, new SourceLocation(1, 7), ReferenceSearchOptions.All);
                refs.Select(r => (r.uri, r.range.start.line)).Should().Equal((module.Uri, 0), (usersUri, 0), (usersUri, 1));
                log.Received(3).Log(TraceEventType.Warning, Arg.Any<string>());
            }
        }

        [TestMethod, Priority(0)]
        public async Task ReferenceInChangeThatIsNotParsedYet() {
            await CreateServicesAsync(TestData.GetTestSpecificRootPath(), PythonVersions.LatestAvailable3X);
            var rdt = Services.GetService<IRunningDocumentTable>();
            var module = rdt.OpenDocument(TestData.GetDefaultModuleUri(), "class User:\n    pass\n");
            var users = rdt.OpenDocument(TestData.GetTestSpecificUri("users.py"), "user = 1\n");
            await Services.GetService<IPythonAnalyzer>().WaitForCompleteAnalysisAsync();

            users.NewAst += (s, e) => Thread.Sleep(500); // The parse ends later.
            users.Update(new[] { DocumentChange.ReplaceAll("from module import User\nuser = User()\n") });
            var refs = await new ReferenceSource(Services).FindAllReferencesAsync(module.Uri, new SourceLocation(1, 7), ReferenceSearchOptions.All);
            refs.Select(r => (r.uri, r.range.start.line)).Should().Equal((module.Uri, 0), (users.Uri, 0), (users.Uri, 1));
        }

        [TestMethod, Priority(0)]
        public async Task ImportLoopThroughPackage() {
            const string databaseCode = @"
class Base:
    pass

def create_tables():
    from models import Order, User
    return [Order, User]
";
            const string packageCode = @"
from models.order import Order
from models.user import User
";
            const string userCode = @"
from database import Base

class User(Base):
    pass
";
            const string orderCode = @"
from database import Base
from models.user import User

class Order(Base):
    def owner(self) -> User:
        return User()
";
            const string apiCode = @"
from models import Order, User

def get_user() -> User:
    return User()

def get_order() -> Order:
    return Order()
";
            var databaseUri = await TestData.CreateTestSpecificFileAsync("database.py", databaseCode);
            var packageUri = await TestData.CreateTestSpecificFileAsync(Path.Combine("models", "__init__.py"), packageCode);
            var userUri = await TestData.CreateTestSpecificFileAsync(Path.Combine("models", "user.py"), userCode);
            var orderUri = await TestData.CreateTestSpecificFileAsync(Path.Combine("models", "order.py"), orderCode);
            var apiUri = await TestData.CreateTestSpecificFileAsync("api.py", apiCode);

            await GetAnalysisAsync("import api");
            var rs = new ReferenceSource(Services);

            var userRefs = await rs.FindAllReferencesAsync(userUri, new SourceLocation(4, 7), ReferenceSearchOptions.All);
            userRefs.Should().OnlyHaveUniqueItems(r => new { r.uri, r.range.start.line, r.range.start.character });
            userRefs.Where(r => r.uri == databaseUri).Select(r => r.range.start.line).Should().Equal(5, 6);
            userRefs.Where(r => r.uri == packageUri).Select(r => r.range.start.line).Should().Equal(2);
            userRefs.Where(r => r.uri == orderUri).Select(r => r.range.start.line).Should().Equal(2, 5, 6);
            userRefs.Where(r => r.uri == apiUri).Select(r => r.range.start.line).Should().Equal(1, 3, 4);

            // These need user.py to be analyzed after database.py. The ones above need the opposite.
            var baseRefs = await rs.FindAllReferencesAsync(databaseUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);
            baseRefs.Where(r => r.uri == userUri).Select(r => r.range.start.line).Should().Equal(1, 3);
            baseRefs.Where(r => r.uri == orderUri).Select(r => r.range.start.line).Should().Equal(1, 4);

            var orderRefs = await rs.FindAllReferencesAsync(orderUri, new SourceLocation(5, 7), ReferenceSearchOptions.All);
            orderRefs.Should().OnlyHaveUniqueItems(r => new { r.uri, r.range.start.line, r.range.start.character });
            orderRefs.Where(r => r.uri == databaseUri).Select(r => r.range.start.line).Should().Equal(5, 6);
            orderRefs.Where(r => r.uri == packageUri).Select(r => r.range.start.line).Should().Equal(1);
            orderRefs.Where(r => r.uri == apiUri).Select(r => r.range.start.line).Should().Equal(1, 6, 7);
        }

        [TestMethod, Priority(0)]
        public async Task CallToFunctionInAnotherFile() {
            const string modelsCode = @"
class User:
    pass
";
            // The return values depend on the arguments, so each call evaluates the function again,
            // and a default argument value that is not known.
            const string helpersCode = @"
from models import User

def create(name):
    user = User()
    return name

def load(name):
    from models import User
    return name

def convert(name, options=User.missing):
    return name
";
            const string code = @"
from helpers import convert, create, load

a = create('a')
b = load('b')
c = convert('c')

# Positions of the names in helpers.py are inside this file too, so that references to them can be told from no references.
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);
            var helpersUri = await TestData.CreateTestSpecificFileAsync("helpers.py", helpersCode);

            await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == helpersUri).Select(r => r.range.start.line).Should().Equal(1, 4, 8, 11);
            refs.Select(r => r.uri).Distinct().Should().BeEquivalentTo(modelsUri, helpersUri);
        }

        [TestMethod, Priority(0)]
        public async Task ForwardReferenceInIndex() {
            const string modelsCode = @"
class User:
    pass
";
            const string code = @"
from typing import List
from models import User

def users() -> List['User']:
    return [User()]
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs = refs.Where(r => r.uri == analysis.Document.Uri).ToArray();
            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(2, 19, 2, 23);
            refs[1].range.Should().Be(4, 21, 4, 25);
            refs[2].range.Should().Be(5, 12, 5, 16);
        }

        [DataTestMethod, Priority(0)]
        [DataRow("User", 0)]
        [DataRow("Optional[User]", 9)]
        [DataRow("List[User]", 5)]
        [DataRow("Union[User, str]", 6)]
        [DataRow("User | None", 0)]
        [DataRow("None | User", 7)]
        [DataRow("User | str", 0)]
        [DataRow("list[User]", 5)]
        [DataRow("dict[str, User]", 10)]
        [DataRow("tuple[User, ...]", 6)]
        [DataRow("list[User] | None", 5)]
        [DataRow("dict[str, list[User]]", 15)]
        [DataRow("Callable[[User], str]", 10)]
        [DataRow("Annotated[User, 'text']", 10)]
        [DataRow("models.User", 7)]
        [DataRow("models.User | None", 7)]
        [DataRow("\"User\"", 1)]
        [DataRow("'User'", 1)]
        [DataRow("'''User'''", 3)]
        [DataRow("r'User'", 2)]
        [DataRow("' User '", 2)]
        [DataRow("'User | None'", 1)]
        [DataRow("'User' | None", 1)]
        [DataRow("'models.User'", 8)]
        [DataRow("List['User']", 6)]
        [DataRow("List[\"User\"]", 6)]
        [DataRow("Dict[str, 'User']", 11)]
        [DataRow("Callable[['User'], str]", 11)]
        [DataRow("'List[\"User\"]'", 7)]
        public async Task Annotation(string annotation, int offset) {
            const string modelsCode = @"
class User:
    pass
";
            var code = $@"
import models
from typing import Annotated, Callable, Dict, List, Optional, Union
from models import User

def set(user: {annotation}):
    pass

def get1() -> {annotation}:
    pass
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs = refs.Where(r => r.uri == analysis.Document.Uri).ToArray();
            var column = 14 + offset;
            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(3, 19, 3, 23);
            refs[1].range.Should().Be(5, column, 5, column + 4);
            refs[2].range.Should().Be(8, column, 8, column + 4);
        }

        [TestMethod, Priority(0)]
        public async Task AnnotationOnSeveralLines() {
            const string modelsCode = @"
class User:
    pass
";
            const string code = @"
from models import User

def get(user: '''
    User |
    None
''') -> dict[
        str,
        'User'
]:
    pass
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs = refs.Where(r => r.uri == analysis.Document.Uri).ToArray();
            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(1, 19, 1, 23);
            refs[1].range.Should().Be(4, 4, 4, 8);
            refs[2].range.Should().Be(8, 9, 8, 13);
        }

        [DataTestMethod, Priority(0)]
        [DataRow("Literal['User']")]
        [DataRow("typing.Literal['User', 'Order']")]
        [DataRow("Annotated[int, 'User']")]
        [DataRow("Annotated[int, field('User')]")]
        [DataRow("field('User')")]
        [DataRow("'User name'")]
        [DataRow("'the User'")]
        [DataRow("b'User'")]
        [DataRow("'\\x55ser'")]
        [DataRow("'Us' 'er'")]
        public async Task AnnotationWithStringThatIsNotType(string annotation) {
            const string modelsCode = @"
class User:
    pass
";
            var code = $@"
import typing
from typing import Annotated, Literal
from models import User

def field(name):
    return name

def set(user: {annotation}) -> {annotation}:
    pass
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == analysis.Document.Uri).Select(r => r.range.start.line).Should().Equal(3);
        }

        [TestMethod, Priority(0)]
        public async Task AnnotationWithDependency() {
            const string code = @"
from typing import Annotated

def depends(dependency):
    return dependency

def load():
    return 1

def get(user: Annotated[int, depends(load)], other: Annotated[int, depends(lambda load: load)]):
    pass
";
            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 5), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);
            refs[0].range.Should().Be(6, 4, 6, 8);
            refs[1].range.Should().Be(9, 37, 9, 41);
        }

        [TestMethod, Priority(0)]
        public async Task AnnotationWithNameThatIsAlsoParameterOrMember() {
            const string code = @"
class User:
    pass

def merge(User: User | None, other: User | None) -> User | None:
    pass

class Account:
    User: User

    def set(self, user: User | None):
        pass

class Group:
    @property
    def User(self) -> User | None:
        pass

    def find(self) -> 'User':
        pass
";
            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Should().HaveCount(8);
            refs[0].range.Should().Be(1, 6, 1, 10);
            refs[1].range.Should().Be(4, 16, 4, 20);
            refs[2].range.Should().Be(4, 36, 4, 40);
            refs[3].range.Should().Be(4, 52, 4, 56);
            refs[4].range.Should().Be(8, 10, 8, 14);
            refs[5].range.Should().Be(10, 24, 10, 28);
            refs[6].range.Should().Be(15, 22, 15, 26);
            refs[7].range.Should().Be(18, 23, 18, 27);
        }

        [TestMethod, Priority(0)]
        public async Task AnnotationWithInnerClass() {
            const string code = @"
class User:
    class Address:
        pass

    def move(self, address: Address | None) -> 'list[User.Address]':
        pass
";
            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(3, 11), ReferenceSearchOptions.All);

            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(2, 10, 2, 17);
            refs[1].range.Should().Be(5, 28, 5, 35);
            refs[2].range.Should().Be(5, 58, 5, 65);
        }

        [TestMethod, Priority(0)]
        public async Task AnnotationBeforeImport() {
            const string modelsCode = @"
class User:
    pass
";
            const string code = @"
def get() -> 'User | None':
    pass

from models import User
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs = refs.Where(r => r.uri == analysis.Document.Uri).ToArray();
            refs.Should().HaveCount(2);
            refs[0].range.Should().Be(1, 14, 1, 18);
            refs[1].range.Should().Be(4, 19, 4, 23);
        }

        [DataTestMethod, Priority(0)]
        [DataRow("models.")]
        [DataRow("models. | None")]
        [DataRow("'models.'")]
        [DataRow("list[")]
        [DataRow("list['")]
        [DataRow("'list['")]
        [DataRow("")]
        public async Task AnnotationWithError(string annotation) {
            const string modelsCode = @"
class User:
    pass
";
            var code = $@"
import models
from models import User

def get() -> User | None:
    pass

def set(user: {annotation}):
    pass
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == analysis.Document.Uri).Select(r => r.range.start.line).Should().Equal(2, 4);
        }

        [TestMethod, Priority(0)]
        public async Task CallToFunctionInAnotherFileThatCallsBack() {
            const string modelsCode = @"
class User:
    pass
";
            const string helpersCode = @"
from api import find

def run(name):
    user = find()
    return name
";
            // The call evaluates run() in helpers.py, which is the first to evaluate find().
            const string apiCode = @"
from helpers import run

def start():
    name = run('a')
    return name

def find():
    from models import User
    return User()
";
            var modelsUri = await TestData.CreateTestSpecificFileAsync("models.py", modelsCode);
            await TestData.CreateTestSpecificFileAsync("helpers.py", helpersCode);
            var apiUri = await TestData.CreateTestSpecificFileAsync("api.py", apiCode);

            await GetAnalysisAsync("import api");
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(modelsUri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == apiUri).Select(r => r.range.start.line).Should().Equal(8, 9);
            refs.Select(r => r.uri).Distinct().Should().BeEquivalentTo(modelsUri, apiUri);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFileWithLongAnalysis() {
            const string code = @"
class User:
    pass
";
            var referencingCode = new StringBuilder("from module import User\n");
            for (var i = 0; i < 8000; i++) {
                referencingCode.Append($"v{i} = [str({i}), {{'k': str({i})}}]\n");
            }
            referencingCode.Append("user = User()\n");
            var referencingUri = await TestData.CreateTestSpecificFileAsync("module2.py", referencingCode.ToString());

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == referencingUri).Select(r => r.range.start.line).Should().Equal(0, 8001);
        }

        [TestMethod, Priority(0)]
        public async Task ClosedFileWithManyAsserts() {
            const string code = @"
class User:
    pass
";
            // The linter records the names in an assert statement, after the analysis of the file.
            var names = string.Join(", ", Enumerable.Repeat("str", 100));
            var referencingCode = new StringBuilder("from module import User\n");
            for (var i = 0; i < 1000; i++) {
                referencingCode.Append($"assert ({names})\n");
            }
            referencingCode.Append("assert User\n");
            var referencingUri = await TestData.CreateTestSpecificFileAsync("module2.py", referencingCode.ToString());

            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(2, 7), ReferenceSearchOptions.All);

            refs.Where(r => r.uri == referencingUri).Select(r => r.range.start.line).Should().Equal(0, 1001);
        }

        [TestMethod, Priority(0)]
        public async Task UnrelatedFiles() {
            const string code = @"
from bar import baz

class spam:
    __bug__ = 0

def eggs(ham: spam):
    return baz(ham.__bug__)
";
            const string barCode = @"
def baz(quux):
    pass
";
            await TestData.CreateTestSpecificFileAsync("bar.py", barCode);
            var analysis = await GetAnalysisAsync(code);

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(5, 8), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);

            refs[0].range.Should().Be(4, 4, 4, 11);
            refs[0].uri.Should().Be(analysis.Document.Uri);
            refs[1].range.Should().Be(7, 19, 7, 26);
            refs[1].uri.Should().Be(analysis.Document.Uri);
        }

        [TestMethod, Priority(0)]
        public async Task RemoveReference() {
            const string code1 = @"
x = 1

def func(x):
    return x

y = func(x)
x = 2
";
            var uri1 = TestData.GetDefaultModuleUri();
            var uri2 = TestData.GetNextModuleUri();

            const string code2 = @"
from module import x, y
a = x
b = y
";
            await CreateServicesAsync(PythonVersions.LatestAvailable3X, uri1.AbsolutePath);

            var rdt = Services.GetService<IRunningDocumentTable>();
            var doc1 = rdt.OpenDocument(uri1, code1);
            var doc2 = rdt.OpenDocument(uri2, code2);

            var analysis = await GetDocumentAnalysisAsync(doc1);

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 1), ReferenceSearchOptions.All);

            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(6, 0, 6, 1);
            refs[0].uri.Should().Be(uri1);
            refs[1].range.Should().Be(1, 22, 1, 23);
            refs[1].uri.Should().Be(uri2);
            refs[2].range.Should().Be(3, 4, 3, 5);
            refs[2].uri.Should().Be(uri2);

            doc2.Update(new[] {
                new DocumentChange {
                    InsertedText = string.Empty,
                    ReplacedSpan = new SourceSpan(4, 1, 4, 6)
                },
                new DocumentChange {
                    InsertedText = string.Empty,
                    ReplacedSpan = new SourceSpan(2, 21, 2, 24)
                }
            });
            await GetDocumentAnalysisAsync(doc2);

            refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 1), ReferenceSearchOptions.All);

            refs.Should().HaveCount(1);
            refs[0].range.Should().Be(6, 0, 6, 1);
            refs[0].uri.Should().Be(uri1);
        }

        [TestMethod, Priority(0)]
        public async Task RemoveReferenceInImportLoop() {
            const string usersCode = @"
from orders import Order

class User:
    def last_order(self) -> Order:
        return Order()
";
            const string ordersCode = @"
from users import User

class Order:
    def owner(self) -> User:
        return User()
";
            var usersUri = await TestData.CreateTestSpecificFileAsync("users.py", usersCode);
            var ordersUri = await TestData.CreateTestSpecificFileAsync("orders.py", ordersCode);

            await GetAnalysisAsync("from orders import Order");
            var orders = Services.GetService<IRunningDocumentTable>().OpenDocument(ordersUri, ordersCode);
            await GetDocumentAnalysisAsync(orders);

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(usersUri, new SourceLocation(4, 7), ReferenceSearchOptions.All);
            refs.Where(r => r.uri == ordersUri).Select(r => r.range.start.line).Should().Equal(1, 4, 5);

            orders.Update(new[] {
                new DocumentChange {
                    InsertedText = "None",
                    ReplacedSpan = new SourceSpan(6, 16, 6, 22)
                }
            });
            await GetDocumentAnalysisAsync(orders);

            refs = await rs.FindAllReferencesAsync(usersUri, new SourceLocation(4, 7), ReferenceSearchOptions.All);
            refs.Where(r => r.uri == ordersUri).Select(r => r.range.start.line).Should().Equal(1, 4);
        }

        [TestMethod, Priority(0)]
        public async Task RemoveReferenceNested() {
            const string code1 = @"
x = 1

def func(x):
    return x

y = func(x)
x = 2
";
            const string code2 = @"
from module import x, y
a = x
b = y
";
            var code3 = @"
from module1 import x, y
a = x
b = y
";
            var uri1 = TestData.GetDefaultModuleUri();
            var uri2 = TestData.GetNextModuleUri();
            var uri3 = TestData.GetNextModuleUri();

            await CreateServicesAsync(PythonVersions.LatestAvailable3X, uri1.AbsolutePath);

            var rdt = Services.GetService<IRunningDocumentTable>();
            var doc1 = rdt.OpenDocument(uri1, code1);
            var doc2 = rdt.OpenDocument(uri2, code2);
            var doc3 = rdt.OpenDocument(uri3, code3);

            var analysis = await GetDocumentAnalysisAsync(doc1);

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 1), ReferenceSearchOptions.All);

            refs.Should().HaveCount(5);
            refs[0].range.Should().Be(6, 0, 6, 1);
            refs[0].uri.Should().Be(uri1);
            refs[1].range.Should().Be(1, 22, 1, 23);
            refs[1].uri.Should().Be(uri2);
            refs[2].range.Should().Be(3, 4, 3, 5);
            refs[2].uri.Should().Be(uri2);
            refs[3].range.Should().Be(1, 23, 1, 24);
            refs[3].uri.Should().Be(uri3);
            refs[4].range.Should().Be(3, 4, 3, 5);
            refs[4].uri.Should().Be(uri3);

            doc3.Update(new[] {
                new DocumentChange {
                    InsertedText = string.Empty,
                    ReplacedSpan = new SourceSpan(4, 1, 4, 6)
                },
                new DocumentChange {
                    InsertedText = string.Empty,
                    ReplacedSpan = new SourceSpan(2, 22, 2, 25)
                }
            });
            await GetDocumentAnalysisAsync(doc3);

            refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(7, 1), ReferenceSearchOptions.All);

            refs.Should().HaveCount(3);
            refs[0].range.Should().Be(6, 0, 6, 1);
            refs[0].uri.Should().Be(uri1);
            refs[1].range.Should().Be(1, 22, 1, 23);
            refs[1].uri.Should().Be(uri2);
            refs[2].range.Should().Be(3, 4, 3, 5);
            refs[2].uri.Should().Be(uri2);
        }

        [TestMethod, Priority(0)]
        public async Task UpdateReferencesOnEdit() {
            const string code = @"
import logging

logging.getLogger()
";
            var uri = TestData.GetDefaultModuleUri();
            await CreateServicesAsync(PythonVersions.LatestAvailable3X, uri.AbsolutePath);

            var rdt = Services.GetService<IRunningDocumentTable>();
            var doc = rdt.OpenDocument(uri, code);
            await Services.GetService<IPythonAnalyzer>().WaitForCompleteAnalysisAsync();
            var analysis = await GetDocumentAnalysisAsync(doc);

            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(4, 12), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);
            refs[0].range.start.line.Should().BeGreaterThan(1);
            refs[0].uri.AbsolutePath.Should().Contain("logging");
            refs[1].range.Should().Be(3, 8, 3, 17);
            refs[1].uri.Should().Be(uri);

            doc.Update(new[] {
                new DocumentChange {
                    InsertedText = Environment.NewLine,
                    ReplacedSpan = new SourceSpan(3, 1, 3, 1)
                },
            });
            await GetDocumentAnalysisAsync(doc);

            refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(5, 12), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);
            refs[0].range.start.line.Should().BeGreaterThan(1);
            refs[0].uri.AbsolutePath.Should().Contain("logging");
            refs[1].range.Should().Be(4, 8, 4, 17);
            refs[1].uri.Should().Be(uri);
        }

        [TestMethod, Priority(0)]
        public async Task EmptyAnalysis() {
            await GetAnalysisAsync(string.Empty);
            var rs = new ReferenceSource(Services);
            var references = await rs.FindAllReferencesAsync(null, new SourceLocation(1, 1), ReferenceSearchOptions.All);
            references.Should().BeEmpty();
        }

        [TestMethod, Priority(0)]
        public async Task DelStatement1() {
            const string code = @"
def func(a, b):
    return a+b

del func
";
            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(5, 6), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);
            refs[0].range.Should().Be(1, 4, 1, 8);
            refs[0].uri.Should().Be(analysis.Document.Uri);
            refs[1].range.Should().Be(4, 4, 4, 8);
            refs[1].uri.Should().Be(analysis.Document.Uri);
        }

        [TestMethod, Priority(0)]
        public async Task DelStatement2() {
            const string code = @"
def func1(a, b):
    return a+b

def func2(a, b):
    return a+b

del (func1, func2)
";
            var analysis = await GetAnalysisAsync(code);
            var rs = new ReferenceSource(Services);
            var refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(8, 6), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);
            refs[0].range.Should().Be(1, 4, 1, 9);
            refs[0].uri.Should().Be(analysis.Document.Uri);
            refs[1].range.Should().Be(7, 5, 7, 10);
            refs[1].uri.Should().Be(analysis.Document.Uri);

            refs = await rs.FindAllReferencesAsync(analysis.Document.Uri, new SourceLocation(8, 14), ReferenceSearchOptions.All);

            refs.Should().HaveCount(2);
            refs[0].range.Should().Be(4, 4, 4, 9);
            refs[0].uri.Should().Be(analysis.Document.Uri);
            refs[1].range.Should().Be(7, 12, 7, 17);
            refs[1].uri.Should().Be(analysis.Document.Uri);
        }

        private async Task<(IDiagnosticsService, ILogger)> CreateServicesWithSubstitutesAsync() {
            var diagnostics = Substitute.For<IDiagnosticsService>();
            var log = Substitute.For<ILogger>();
            var sm = CreateServiceManager();
            sm.AddService(diagnostics, typeof(IDiagnosticsService)).AddService(log, typeof(ILogger));
            await CreateServicesAsync(TestData.GetTestSpecificRootPath(), PythonVersions.LatestAvailable3X, null, sm);
            return (diagnostics, log);
        }

        // The analyzer sends diagnostics right before it reports that the file is analyzed.
        private static void PauseAnalysis(IDiagnosticsService diagnostics, Uri uri, ManualResetEventSlim resume)
            => diagnostics
                .When(d => d.Replace(uri, Arg.Any<IEnumerable<DiagnosticsEntry>>(), DiagnosticSource.Linter))
                .Do(_ => resume.Wait(TimeSpan.FromSeconds(30)));
    }
}
