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
using System.Linq;
using Microsoft.Python.Core.IO;

namespace Microsoft.Python.LanguageServer.Sources {
    /// <summary>
    /// Remembers which identifiers each file contains, so that a references search
    /// reads a file again only after it changed on disk.
    /// </summary>
    internal sealed class FileIdentifierCache {
        private readonly ConcurrentDictionary<string, FileIdentifiers> _files = new ConcurrentDictionary<string, FileIdentifiers>();
        private readonly IFileSystem _fileSystem;

        public FileIdentifierCache(IFileSystem fileSystem) {
            _fileSystem = fileSystem;
        }

        /// <summary>
        /// Checks if the file contains all the identifiers, given as <see cref="GetIdentifiers"/> returns them.
        /// Identifiers are compared by hash, so in rare cases the answer is true for a file without them.
        /// </summary>
        public bool ContainsAll(string filePath, int[] identifiers) {
            var fileIdentifiers = GetFileIdentifiers(filePath);
            return identifiers.Length > 0 && identifiers.All(i => Array.BinarySearch(fileIdentifiers, i) >= 0);
        }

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

        private int[] GetFileIdentifiers(string filePath) {
            var lastWriteTime = _fileSystem.GetLastWriteTimeUtc(filePath);
            if (_files.TryGetValue(filePath, out var file) && file.LastWriteTime == lastWriteTime) {
                return file.Identifiers;
            }

            // A file that can't be read has no identifiers until it changes.
            var content = _fileSystem.ReadTextWithRetry(filePath);
            var identifiers = GetIdentifiers(content ?? string.Empty);
            _files[filePath] = new FileIdentifiers(lastWriteTime, identifiers);
            return identifiers;
        }

        private sealed class FileIdentifiers {
            public DateTime LastWriteTime { get; }
            public int[] Identifiers { get; }

            public FileIdentifiers(DateTime lastWriteTime, int[] identifiers) {
                LastWriteTime = lastWriteTime;
                Identifiers = identifiers;
            }
        }
    }
}
