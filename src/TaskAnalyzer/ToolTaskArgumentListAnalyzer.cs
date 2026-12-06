// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.Build.TaskAuthoring.Analyzer
{
    /// <summary>
    /// Reports ToolTask code that builds a command line as one string instead of a list of arguments.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class ToolTaskArgumentListAnalyzer : DiagnosticAnalyzer
    {
        private const string GenerateCommandLineCommands = nameof(GenerateCommandLineCommands);
        private const string GenerateResponseFileCommands = nameof(GenerateResponseFileCommands);
        private const string GenerateCommandLineArguments = nameof(GenerateCommandLineArguments);
        private const string GenerateResponseFileArguments = nameof(GenerateResponseFileArguments);
        private const string AppendTextUnquoted = nameof(AppendTextUnquoted);
        private const string AppendSwitchUnquotedIfNotNull = nameof(AppendSwitchUnquotedIfNotNull);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            ImmutableArray.Create(DiagnosticDescriptors.PreferToolTaskArgumentList, DiagnosticDescriptors.RawCommandLineText);

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterCompilationStartAction(OnCompilationStart);
        }

        private static void OnCompilationStart(CompilationStartAnalysisContext context)
        {
            INamedTypeSymbol? toolTaskType = context.Compilation.GetTypeByMetadataName(WellKnownTypeNames.ToolTaskFullName);
            if (toolTaskType is not null &&
                !toolTaskType.GetMembers(GenerateCommandLineArguments).IsEmpty &&
                !toolTaskType.GetMembers(GenerateResponseFileArguments).IsEmpty)
            {
                context.RegisterSymbolAction(
                    symbolContext => AnalyzeMethod(symbolContext, toolTaskType),
                    SymbolKind.Method);
            }

            INamedTypeSymbol? commandLineBuilderType = context.Compilation.GetTypeByMetadataName(WellKnownTypeNames.CommandLineBuilderFullName);
            if (commandLineBuilderType is not null)
            {
                context.RegisterOperationAction(
                    operationContext => AnalyzeInvocation(operationContext, commandLineBuilderType),
                    OperationKind.Invocation);
            }
        }

        private static void AnalyzeMethod(SymbolAnalysisContext context, INamedTypeSymbol toolTaskType)
        {
            var method = (IMethodSymbol)context.Symbol;
            if (!method.IsOverride || method.Parameters.Length != 0)
            {
                return;
            }

            string? argumentMethodName = method.Name switch
            {
                GenerateCommandLineCommands => GenerateCommandLineArguments,
                GenerateResponseFileCommands => GenerateResponseFileArguments,
                _ => null,
            };

            if (argumentMethodName is null ||
                !OverridesToolTaskMethod(method, toolTaskType) ||
                HasArgumentOverride(method.ContainingType, toolTaskType, argumentMethodName))
            {
                return;
            }

            foreach (Location location in method.Locations)
            {
                if (location.IsInSource)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.PreferToolTaskArgumentList,
                        location,
                        method.ContainingType.Name,
                        method.Name,
                        argumentMethodName));
                    return;
                }
            }
        }

        private static bool OverridesToolTaskMethod(IMethodSymbol method, INamedTypeSymbol toolTaskType)
        {
            for (IMethodSymbol? current = method.OverriddenMethod; current is not null; current = current.OverriddenMethod)
            {
                if (SymbolEqualityComparer.Default.Equals(current.ContainingType.OriginalDefinition, toolTaskType))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns true if the type or a base type below ToolTask overrides the argument-list method.
        /// </summary>
        private static bool HasArgumentOverride(INamedTypeSymbol type, INamedTypeSymbol toolTaskType, string argumentMethodName)
        {
            for (INamedTypeSymbol? current = type;
                current is not null && !SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, toolTaskType);
                current = current.BaseType)
            {
                foreach (ISymbol member in current.GetMembers(argumentMethodName))
                {
                    if (member is IMethodSymbol { IsOverride: true, Parameters.Length: 0 })
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol commandLineBuilderType)
        {
            var invocation = (IInvocationOperation)context.Operation;
            IMethodSymbol method = invocation.TargetMethod;
            if (method.Name is not (AppendTextUnquoted or AppendSwitchUnquotedIfNotNull) ||
                !SymbolEqualityComparer.Default.Equals(method.ContainingType.OriginalDefinition, commandLineBuilderType))
            {
                return;
            }

            foreach (IArgumentOperation argument in invocation.Arguments)
            {
                // The switch name and delimiter are written by the task author; the value can come from the user.
                if (argument.Parameter is null ||
                    argument.Parameter.Name is "switchName" or "delimiter" ||
                    IsSafeText(argument.Value))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RawCommandLineText,
                    invocation.Syntax.GetLocation(),
                    method.Name));
                return;
            }
        }

        /// <summary>
        /// Returns true for constant text that is the same argument before and after command-line parsing.
        /// </summary>
        private static bool IsSafeText(IOperation value)
        {
            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            if (value is IConditionalOperation conditional)
            {
                return conditional.WhenFalse is not null && IsSafeText(conditional.WhenTrue) && IsSafeText(conditional.WhenFalse);
            }

            if (!value.ConstantValue.HasValue)
            {
                return false;
            }

            if (value.ConstantValue.Value is not string text)
            {
                return value.ConstantValue.Value is null;
            }

            // Whitespace alone separates arguments, which CommandLineBuilder tracks.
            bool hasWhitespace = false;
            bool hasOtherCharacters = false;
            foreach (char character in text)
            {
                if (character == '"')
                {
                    return false;
                }

                if (char.IsWhiteSpace(character))
                {
                    hasWhitespace = true;
                }
                else
                {
                    hasOtherCharacters = true;
                }
            }

            return !(hasWhitespace && hasOtherCharacters);
        }
    }
}
