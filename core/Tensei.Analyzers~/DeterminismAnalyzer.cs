using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tensei.Analyzers
{
    /// <summary>
    /// Enforces the determinism rules of 10-game-rules §17 on library extensions (files under an "Extensions" folder):
    /// TENSEI001 no float/double; TENSEI002 no banned APIs (RNG, clocks, GUIDs, threads, IO, reflection, environment,
    /// GetHashCode, Dictionary/HashSet enumeration); TENSEI003 no static mutable state.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DeterminismAnalyzer : DiagnosticAnalyzer
    {
        public static readonly DiagnosticDescriptor NoFloat = new DiagnosticDescriptor("TENSEI001", "No floating point in the sim",
            "'{0}' is not allowed in a library extension: the sim is integer-only (10-game-rules §17)", "Determinism", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor Banned = new DiagnosticDescriptor("TENSEI002", "Banned API",
            "'{0}' is not allowed in a library extension: it breaks determinism or the sandbox (10-game-rules §17)", "Determinism", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor StaticState = new DiagnosticDescriptor("TENSEI003", "No static mutable state",
            "Static field '{0}' must be const or readonly in a library extension", "Determinism", DiagnosticSeverity.Error, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(NoFloat, Banned, StaticState);

        private static readonly string[] BannedTypes =
        {
            "System.Random", "System.DateTime", "System.DateTimeOffset", "System.Guid", "System.Environment", "System.Diagnostics.Stopwatch",
            "System.Diagnostics.Process", "System.Activator", "System.AppDomain", "System.GC", "System.Console", "System.TimeZoneInfo",
            "System.Collections.Generic.Dictionary", "System.Collections.Generic.HashSet",
        };

        private static readonly string[] BannedNamespaces =
        {
            "System.Threading", "System.IO", "System.Net", "System.Reflection", "System.Runtime.InteropServices", "System.Security.Cryptography",
            "MoonSharp",
        };

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(PredefinedType, SyntaxKind.PredefinedType);
            context.RegisterSyntaxNodeAction(Name, SyntaxKind.IdentifierName, SyntaxKind.GenericName);
            context.RegisterSyntaxNodeAction(Literal, SyntaxKind.NumericLiteralExpression);
            context.RegisterSyntaxNodeAction(Field, SyntaxKind.FieldDeclaration);
            context.RegisterSyntaxNodeAction(Invocation, SyntaxKind.InvocationExpression);
        }

        private static bool InScope(SyntaxNodeAnalysisContext c)
        {
            var path = (c.Node.SyntaxTree.FilePath ?? "").Replace('\\', '/');
            return path.Contains("/Extensions/");
        }

        private static void PredefinedType(SyntaxNodeAnalysisContext c)
        {
            if (!InScope(c)) return;
            var k = ((PredefinedTypeSyntax)c.Node).Keyword.Kind();
            if (k == SyntaxKind.FloatKeyword || k == SyntaxKind.DoubleKeyword)
                c.ReportDiagnostic(Diagnostic.Create(NoFloat, c.Node.GetLocation(), c.Node.ToString()));
        }

        private static void Literal(SyntaxNodeAnalysisContext c)
        {
            if (!InScope(c)) return;
            // attribute arguments (Param Min/Max) are metadata, not sim arithmetic
            if (c.Node.FirstAncestorOrSelf<AttributeSyntax>() != null) return;
            var t = c.SemanticModel.GetTypeInfo(c.Node).Type;
            if (t != null && (t.SpecialType == SpecialType.System_Double || t.SpecialType == SpecialType.System_Single))
                c.ReportDiagnostic(Diagnostic.Create(NoFloat, c.Node.GetLocation(), c.Node.ToString()));
        }

        private static void Name(SyntaxNodeAnalysisContext c)
        {
            if (!InScope(c)) return;
            var sym = c.SemanticModel.GetSymbolInfo(c.Node).Symbol;
            if (sym == null) return;
            var type = sym as INamedTypeSymbol ?? sym.ContainingType;
            if (type != null)
            {
                var full = type.OriginalDefinition.ContainingNamespace?.ToDisplayString() + "." + type.OriginalDefinition.Name;
                foreach (var b in BannedTypes)
                    if (full == b) { c.ReportDiagnostic(Diagnostic.Create(Banned, c.Node.GetLocation(), full)); return; }
                if (type.SpecialType == SpecialType.System_Double || type.SpecialType == SpecialType.System_Single)
                {
                    c.ReportDiagnostic(Diagnostic.Create(NoFloat, c.Node.GetLocation(), type.Name));
                    return;
                }
            }
            var ns = (sym as INamespaceSymbol ?? sym.ContainingNamespace)?.ToDisplayString() ?? "";
            foreach (var b in BannedNamespaces)
                if (ns == b || ns.StartsWith(b + ".", System.StringComparison.Ordinal))
                {
                    c.ReportDiagnostic(Diagnostic.Create(Banned, c.Node.GetLocation(), ns));
                    return;
                }
        }

        private static void Invocation(SyntaxNodeAnalysisContext c)
        {
            if (!InScope(c)) return;
            if (!(c.SemanticModel.GetSymbolInfo(c.Node).Symbol is IMethodSymbol m)) return;
            if (m.Name == "GetHashCode") c.ReportDiagnostic(Diagnostic.Create(Banned, c.Node.GetLocation(), "GetHashCode"));
            var rt = m.ReturnType.SpecialType;
            if (rt == SpecialType.System_Double || rt == SpecialType.System_Single)
                c.ReportDiagnostic(Diagnostic.Create(NoFloat, c.Node.GetLocation(), m.ContainingType.Name + "." + m.Name));
        }

        private static void Field(SyntaxNodeAnalysisContext c)
        {
            if (!InScope(c)) return;
            var f = (FieldDeclarationSyntax)c.Node;
            bool isStatic = false, ro = false;
            foreach (var mod in f.Modifiers)
            {
                if (mod.IsKind(SyntaxKind.StaticKeyword)) isStatic = true;
                if (mod.IsKind(SyntaxKind.ReadOnlyKeyword) || mod.IsKind(SyntaxKind.ConstKeyword)) ro = true;
            }
            if (isStatic && !ro)
                foreach (var v in f.Declaration.Variables)
                    c.ReportDiagnostic(Diagnostic.Create(StaticState, v.GetLocation(), v.Identifier.Text));
        }
    }
}
