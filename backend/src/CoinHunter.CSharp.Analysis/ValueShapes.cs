using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CoinHunter.CSharp.Analysis;

// Data-only shapes. No user code runs from construction, comparison or access.
internal static class ValueShapes
{
    internal const int MaxFields = 32;
    internal const int MaxTupleElements = 7;
    internal const int MaxRank = 4;
    internal const int MaxArrayDepth = 8;
    internal static bool Scalar(ITypeSymbol type) => type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Double or SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_String;
    internal static bool Tuple(ITypeSymbol type) => type is INamedTypeSymbol { IsTupleType: true } tuple && tuple.TupleElements.Length is >= 2 and <= MaxTupleElements && tuple.TupleElements.All(field => Scalar(field.Type));
    internal static bool Struct(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct, Arity: 0, IsRefLikeType: false, IsRecord: false } named || named.DeclaringSyntaxReferences.Length != 1 ||
            named.DeclaringSyntaxReferences[0].GetSyntax() is not StructDeclarationSyntax syntax || syntax.BaseList is not null || syntax.TypeParameterList is not null ||
            !(syntax.Parent is CompilationUnitSyntax || syntax.Parent is ClassDeclarationSyntax { Identifier.ValueText: "Player" }) ||
            syntax.Members.Any(member => member is not FieldDeclarationSyntax)) return false;
        var fields = named.GetMembers().OfType<IFieldSymbol>().ToArray();
        return fields.Length is >= 1 and <= MaxFields && fields.All(field => !field.IsStatic && Scalar(field.Type)) &&
            syntax.Members.OfType<FieldDeclarationSyntax>().SelectMany(field => field.Declaration.Variables).All(field => field.Initializer is null);
    }
    internal static bool Value(ITypeSymbol type) => Scalar(type) || Tuple(type) || Struct(type);
    internal static bool Array(ITypeSymbol type, int depth = 0) => depth < MaxArrayDepth && type is IArrayTypeSymbol array && array.Rank is >= 1 and <= MaxRank &&
        (Value(array.ElementType) || Array(array.ElementType, depth + 1));
    internal static bool Collection(ITypeSymbol type) => type is INamedTypeSymbol n && n.ContainingNamespace.ToDisplayString() == "System.Collections.Generic" && (n.Name switch
    {
        "Queue" or "List" => n.TypeArguments.Length == 1 && Value(n.TypeArguments[0]),
        "HashSet" => n.TypeArguments.Length == 1 && n.TypeArguments[0].SpecialType == SpecialType.System_Int32,
        "Dictionary" or "PriorityQueue" => n.TypeArguments.Length == 2 && n.TypeArguments[n.Name == "Dictionary" ? 0 : 1].SpecialType == SpecialType.System_Int32 && Value(n.TypeArguments[n.Name == "Dictionary" ? 1 : 0]),
        _ => false
    });
    internal static bool Allowed(ITypeSymbol type) => type.SpecialType == SpecialType.System_Void || Value(type) || Array(type) || Collection(type);
    internal static int InitializerCount(InitializerExpressionSyntax initializer) => initializer.Expressions.Sum(expression => expression is InitializerExpressionSyntax nested ? InitializerCount(nested) : 1);
}
