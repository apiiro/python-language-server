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

using System.Collections.Generic;
using System.Linq;
using Microsoft.Python.Analysis.Modules;

namespace Microsoft.Python.Analysis.Types {
    /// <summary>
    /// References to one definition. Every analysis of a module creates new objects for its definitions. These objects share
    /// the set, so it still has the references from modules that were analyzed before the last analysis of the definition.
    /// </summary>
    internal sealed class ReferenceSet {
        // Location of the reference and the number of the analysis that found it, see PythonModule.StartedAnalysis.
        private readonly Dictionary<Location, int> _references = new Dictionary<Location, int>();

        public void Add(Location location) {
            var analysis = (location.Module as PythonModule)?.StartedAnalysis ?? 0;
            lock (_references) {
                _references[location] = analysis;
            }
        }

        public void Remove(IPythonModule module) {
            lock (_references) {
                RemoveAll(_references.Keys.Where(l => l.Module == module));
            }
        }

        public IReadOnlyList<Location> GetLocations() {
            lock (_references) {
                // Drop what the last analysis of the referencing module no longer found.
                RemoveAll(_references.Where(r => r.Key.Module is PythonModule m && r.Value < m.CompletedAnalysis).Select(r => r.Key));
                return _references.Keys.ToArray();
            }
        }

        private void RemoveAll(IEnumerable<Location> locations) {
            foreach (var location in locations.ToArray()) {
                _references.Remove(location);
            }
        }
    }
}
