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
using Microsoft.Python.Analysis;
using Microsoft.Python.Analysis.Documents;
using Microsoft.Python.Analysis.Modules;
using Microsoft.Python.Analysis.Types;
using Microsoft.Python.Core;
using Microsoft.Python.Core.IO;
using Microsoft.Python.Core.Text;
using Microsoft.Python.LanguageServer.Protocol;

namespace Microsoft.Python.LanguageServer.Sources {
    internal enum ReferenceSearchOptions {
        All,
        ExcludeLibraries
    }

    internal sealed class ReferenceSource {
        private const int DefaultAnalysisTimeout = 10000;
        private readonly IServiceContainer _services;
        private readonly long _maxCandidateFileSize;
        private readonly FileIdentifierCache _fileIdentifiers;
        private readonly int _analysisTimeout;

        public ReferenceSource(IServiceContainer services, long maxCandidateFileSize = 0, FileIdentifierCache fileIdentifiers = null, int analysisTimeout = DefaultAnalysisTimeout) {
            _services = services;
            _maxCandidateFileSize = maxCandidateFileSize;
            _analysisTimeout = analysisTimeout;
            _fileIdentifiers = fileIdentifiers ?? new FileIdentifierCache(services.GetService<IFileSystem>());
        }

        public async Task<Reference[]> FindAllReferencesAsync(Uri uri, SourceLocation location, ReferenceSearchOptions options, CancellationToken cancellationToken = default) {
            if (uri == null) {
                return Array.Empty<Reference>();
            }

            var wait = new AnalysisWait(_services, _analysisTimeout);
            var references = await FindAllReferencesAsync(uri, location, options, wait, cancellationToken);
            wait.LogIfIncomplete();
            return references;
        }

        private async Task<Reference[]> FindAllReferencesAsync(Uri uri, SourceLocation location, ReferenceSearchOptions options, AnalysisWait wait, CancellationToken cancellationToken) {
            var analysis = await wait.GetCompleteAnalysisAsync(uri, cancellationToken);

            var definitionSource = new DefinitionSource(_services);
            var definition = definitionSource.FindDefinition(analysis, location, out var definingMember);
            if (definition == null) {
                return Array.Empty<Reference>();
            }

            var rootDefinition = definingMember.GetRootDefinition();
            if (rootDefinition == null) {
                return Array.Empty<Reference>();
            }
            
            var name = definingMember.GetName();
            var moduleUri = rootDefinition.Definition?.DocumentUri;
            if (moduleUri == null) {
                return Array.Empty<Reference>();
            }
            
            var rdt = _services.GetService<IRunningDocumentTable>();
            var declaringModule = rdt.GetDocument(moduleUri);

            // If it is an implicitly declared variable, such as function or a class
            // then the location is invalid and the module is null. Use current module.
            if (!string.IsNullOrEmpty(name) && (declaringModule.ModuleType == ModuleType.User || options == ReferenceSearchOptions.All)) {
                return await FindAllReferencesAsync(name, declaringModule, rootDefinition, location, definitionSource, wait, cancellationToken);
            }
            return Array.Empty<Reference>();
        }

        private async Task<Reference[]> FindAllReferencesAsync(string name, IPythonModule declaringModule, ILocatedMember rootDefinition, SourceLocation location, DefinitionSource definitionSource,
            AnalysisWait wait, CancellationToken cancellationToken) {
            var candidateFiles = ScanClosedFiles(name, cancellationToken);
            var reloadRootDefinition = false;

            if (candidateFiles.Count > 0) {
                reloadRootDefinition = await AnalyzeFiles(declaringModule.Interpreter.ModuleResolution, candidateFiles, wait, cancellationToken);
            }

            if (reloadRootDefinition) {
                var analysis = await wait.GetCompleteAnalysisAsync(declaringModule.Uri, cancellationToken);
                var definition = definitionSource.FindDefinition(analysis, location, out var definingMember);
                if (definition == null) {
                    return Array.Empty<Reference>();
                }

                rootDefinition = definingMember.GetRootDefinition();
            }

            return rootDefinition.References
                .Select(r => new Reference { uri = r.DocumentUri, range = r.Span })
                .ToArray();
        }

        private List<(Uri path, long fileSize)> ScanClosedFiles(string name, CancellationToken cancellationToken) {
            var fs = _services.GetService<IFileSystem>();
            var rdt = _services.GetService<IRunningDocumentTable>();
            var interpreter = _services.GetService<IPythonInterpreter>();

            var root = interpreter.ModuleResolution.Root;
            if (root == null) {
                return new List<(Uri, long)>();
            }

            var interpreterPaths = interpreter.ModuleResolution.InterpreterPaths;
            var files = new List<(Uri, long)>();
            var identifiers = FileIdentifierCache.GetIdentifiers(name);

            foreach (var filePath in fs.GetFiles(root, "*.py", SearchOption.AllDirectories).Select(Path.GetFullPath)) {
                try {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Exclude files that are inside interpreter paths such as when
                    // virtual environment is inside the user workspace folder.
                    var fileDirectory = Path.GetDirectoryName(filePath);
                    if (interpreterPaths.Any(p => fs.IsPathUnderRoot(p, fileDirectory))) {
                        continue;
                    }

                    var uri = new Uri(filePath);
                    var doc = rdt.GetDocument(uri);
                    if (doc != null) {
                        continue;
                    }

                    long? fileSize = null;
                    if (_maxCandidateFileSize > 0) {
                        fileSize = fs.FileSize(filePath);
                        if (fileSize > _maxCandidateFileSize) {
                            continue;
                        }
                    }

                    if (_fileIdentifiers.ContainsAll(filePath, identifiers)) {
                        files.Add((uri, fileSize ?? fs.FileSize(filePath)));
                    }
                } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            return files;
        }

        private async Task<bool> AnalyzeFiles(IModuleManagement moduleManagement, IEnumerable<(Uri path, long fileSize)> files, AnalysisWait wait, CancellationToken cancellationToken) {
            var documents = new List<IDocument>();
            foreach (var (path, fileSize) in files) {
                if (moduleManagement.TryAddModulePath(path.ToAbsolutePath(), fileSize, false, out var fullName)) {
                    if (moduleManagement.GetOrLoadModule(fullName) is IDocument document) {
                        documents.Add(document);
                    }
                }
            }

            await wait.ForDocumentsAsync(documents, cancellationToken);
            return documents.Count > 0;
        }
    }
}
