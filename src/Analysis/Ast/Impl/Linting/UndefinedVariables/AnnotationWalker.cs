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

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Python.Analysis.Analyzer;
using Microsoft.Python.Analysis.Types;
using Microsoft.Python.Analysis.Values;
using Microsoft.Python.Core;
using Microsoft.Python.Core.Text;
using Microsoft.Python.Parsing;
using Microsoft.Python.Parsing.Ast;

namespace Microsoft.Python.Analysis.Linting.UndefinedVariables {
    /// <summary>
    /// Adds references from the names in an annotation of a parameter or a return value.
    /// </summary>
    internal sealed class AnnotationWalker : PythonWalker {
        // String without escapes and not joined with another string: its value is the text between the quotes.
        private static readonly Regex StringLiteral =
            new Regex(@"^[rRuU]?('''|""""""|'|"")(?<value>(?:(?!\1)[^\\])+)\1$", RegexOptions.Compiled);

        private readonly IDocumentAnalysis _analysis;

        public AnnotationWalker(IDocumentAnalysis analysis) {
            _analysis = analysis;
        }

        /// <summary>
        /// Adds references from a type. Strings in it are types as well, such as in 'User', List['User'] or 'User | None'.
        /// </summary>
        public void AddFromType(Expression expr) {
            switch (expr) {
                case ParenthesisExpression parenthesis:
                    AddFromType(parenthesis.Expression);
                    break;
                case ConstantExpression constant when constant.Value is string:
                    AddFromType(ParseString(constant));
                    break;
                case BinaryExpression binary when binary.Operator == PythonOperator.BitwiseOr:
                    AddFromType(binary.Left);
                    AddFromType(binary.Right);
                    break;
                case IndexExpression index:
                    index.Target?.Walk(this);
                    AddFromTypeArguments((index.Target as NameExpression)?.Name ?? (index.Target as MemberExpression)?.Name, index.Index);
                    break;
                default:
                    expr?.Walk(this);
                    break;
            }
        }

        private void AddFromTypeArguments(string typeName, Expression arguments) {
            switch (arguments) {
                case Expression _ when typeName == "Literal":
                    // Strings are values.
                    arguments.Walk(this);
                    break;
                case SequenceExpression sequence when typeName == "Annotated":
                    // Only the first item is a type.
                    AddFromType(sequence.Items.FirstOrDefault());
                    foreach (var item in sequence.Items.Skip(1)) {
                        item.Walk(this);
                    }
                    break;
                case SequenceExpression sequence:
                    // Dict[str, User], Callable[[User], str]
                    foreach (var item in sequence.Items) {
                        AddFromTypeArguments(typeName, item);
                    }
                    break;
                default:
                    AddFromType(arguments);
                    break;
            }
        }

        public override bool Walk(NameExpression node) {
            AddFromName(node);
            return false;
        }

        public override bool Walk(MemberExpression node) {
            AddFromMember(node);
            return false;
        }

        // These have variables of their own.
        public override bool Walk(LambdaExpression node) => false;
        public override bool Walk(GeneratorExpression node) => false;
        public override bool Walk(ListComprehension node) => false;
        public override bool Walk(SetComprehension node) => false;
        public override bool Walk(DictionaryComprehension node) => false;

        /// <summary>
        /// Adds reference from the name. Returns type that the name refers to.
        /// </summary>
        private IPythonType AddFromName(NameExpression node) {
            var variable = string.IsNullOrEmpty(node.Name) ? null : FindVariable(node.Name);
            variable?.AddReference(new Location(_analysis.Document, node.IndexSpan));
            return variable.GetPythonType();
        }

        /// <summary>
        /// Adds references from all names in 'models.User'. Returns type that the expression refers to.
        /// </summary>
        private IPythonType AddFromMember(MemberExpression node) {
            IPythonType type = null;
            switch (node.Target) {
                case NameExpression name:
                    type = AddFromName(name);
                    break;
                case MemberExpression member:
                    type = AddFromMember(member);
                    break;
                default:
                    node.Target?.Walk(this);
                    break;
            }

            // The name is empty in code with an error, such as 'models.'.
            if (type == null || string.IsNullOrEmpty(node.Name)) {
                return null;
            }

            var span = node.GetNameSpan(_analysis.Ast).ToIndexSpan(_analysis.Ast);
            type.AddMemberReference(node.Name, _analysis.ExpressionEvaluator, new Location(_analysis.Document, span));
            return type.GetMember(node.Name).GetPythonType();
        }

        /// <summary>
        /// Finds variable that is visible in the current scope. Members of a class are only visible in the class itself.
        /// Attribute or method that has the name of a type, such as in 'date: date', does not hide the type.
        /// </summary>
        private IVariable FindVariable(string name) {
            var currentScope = _analysis.ExpressionEvaluator.CurrentScope;
            for (var scope = currentScope; scope != null; scope = scope.OuterScope) {
                if (scope.Variables.TryGetVariable(name, out var variable) &&
                    (!(scope.Node is ClassDefinition) || scope == currentScope && IsType(variable.Value))) {
                    return variable;
                }
            }
            return null;
        }

        private static bool IsType(IMember value) {
            switch (value?.MemberType) {
                case PythonMemberType.Class:
                case PythonMemberType.Generic:
                case PythonMemberType.Module:
                case PythonMemberType.Union:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Parses expression in the string so that its nodes have positions in the file. Returns null if the string is
        /// not an expression or if its value is not the same as its text in the file.
        /// </summary>
        private Expression ParseString(ConstantExpression node) {
            var content = _analysis.Document.Content;
            if (content == null || node.EndIndex > content.Length) {
                return null;
            }

            var literal = StringLiteral.Match(content.Substring(node.StartIndex, node.EndIndex - node.StartIndex));
            if (!literal.Success) {
                return null;
            }

            var value = literal.Groups["value"];
            var errors = new CollectingErrorSink();
            using (var reader = new StringReader(value.Value)) {
                var expr = Parser.CreateParser(reader, _analysis.Ast.LanguageVersion, new ParserOptions {
                    ErrorSink = errors,
                    InitialSourceLocation = _analysis.Ast.IndexToLocation(node.StartIndex + value.Index),
                    ParseFStringExpression = true // Allows line breaks, as if the expression was in parentheses.
                }).ParseFStrSubExpr();
                return errors.Errors.Count == 0 ? expr : null;
            }
        }
    }
}
