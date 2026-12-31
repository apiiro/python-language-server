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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Python.Core.IO;

namespace Microsoft.Python.LanguageServer.Sources {
    /// <summary>
    /// Remembers which identifiers each Python file of the workspace contains. A references search looks for changes
    /// on disk only if the last look was more than 2 seconds ago, and reads a file again only after it changed.
    /// </summary>
    internal sealed class FileIdentifierCache {
        private static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(2);

        private readonly ConcurrentDictionary<string, FileIdentifiers> _files = new ConcurrentDictionary<string, FileIdentifiers>();
        private readonly IFileSystem _fileSystem;
        private readonly TimeSpan _lifetime;
        private Snapshot _snapshot;
        private int _version;

        public FileIdentifierCache(IFileSystem fileSystem, TimeSpan? lifetime = null) {
            _fileSystem = fileSystem;
            _lifetime = lifetime ?? DefaultLifetime;
        }

        /// <summary>
        /// Returns the Python files in the folder and in all folders inside it. Excluded files are not read.
        /// </summary>
        public IReadOnlyList<FileIdentifiers> GetPythonFiles(string root, Func<string, bool> isExcluded, CancellationToken cancellationToken) {
            var snapshot = _snapshot;
            var version = Volatile.Read(ref _version);
            if (snapshot == null || snapshot.Root != root || snapshot.Version != version || snapshot.Age.Elapsed >= _lifetime) {
                var files = new List<FileIdentifiers>();
                foreach (var filePath in _fileSystem.GetFiles(root, "*.py", SearchOption.AllDirectories).Select(Path.GetFullPath)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    try {
                        if (!isExcluded(filePath)) {
                            files.Add(GetFileIdentifiers(filePath));
                        }
                    } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                _snapshot = snapshot = new Snapshot(root, files, version);
            }
            return snapshot.Files;
        }

        /// <summary>
        /// Makes the next search look for changes on disk, also if another search is looking now.
        /// </summary>
        public void Reset() => Interlocked.Increment(ref _version);

        /// <summary>
        /// Returns sorted hashes of the distinct identifiers in the text. A dotted name has one for each part.
        /// </summary>
        public static int[] GetIdentifiers(string text) {
            var identifiers = new HashSet<int>();
            var start = -1;
            for (var i = 0; i <= text.Length; i++) {
                if (i < text.Length && IsIdentifierPart(text[i])) {
                    start = start < 0 ? i : start;
                    continue;
                }
                if (start >= 0 && !char.IsAsciiDigit(text[start])) {
                    identifiers.Add(string.GetHashCode(text.AsSpan(start, i - start)));
                }
                start = -1;
            }

            var result = identifiers.ToArray();
            Array.Sort(result);
            return result;
        }

        // Outside strings and comments, a non-ASCII character is always part of an identifier.
        private static bool IsIdentifierPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || !char.IsAscii(c);

        private FileIdentifiers GetFileIdentifiers(string filePath) {
            var lastWriteTime = _fileSystem.GetLastWriteTimeUtc(filePath);
            if (_files.TryGetValue(filePath, out var file) && file.LastWriteTime == lastWriteTime) {
                return file;
            }

            // A file that can't be read has no identifiers until it changes.
            var content = _fileSystem.ReadTextWithRetry(filePath);
            return _files[filePath] = new FileIdentifiers(filePath, lastWriteTime, GetIdentifiers(content ?? string.Empty));
        }

        public sealed class FileIdentifiers {
            private readonly int[] _identifiers;

            public string Path { get; }
            public DateTime LastWriteTime { get; }

            public FileIdentifiers(string path, DateTime lastWriteTime, int[] identifiers) {
                Path = path;
                LastWriteTime = lastWriteTime;
                _identifiers = identifiers;
            }

            /// <summary>
            /// Checks if the file contains all the identifiers, given as <see cref="GetIdentifiers"/> returns them.
            /// Identifiers are compared by hash, so in rare cases the answer is true for a file without them.
            /// </summary>
            public bool ContainsAll(int[] identifiers) => identifiers.Length > 0 && identifiers.All(i => Array.BinarySearch(_identifiers, i) >= 0);
        }

        private sealed class Snapshot {
            public string Root { get; }
            public IReadOnlyList<FileIdentifiers> Files { get; }
            public int Version { get; }
            public Stopwatch Age { get; } = Stopwatch.StartNew();

            public Snapshot(string root, IReadOnlyList<FileIdentifiers> files, int version) {
                Root = root;
                Files = files;
                Version = version;
            }
        }
    }
}
