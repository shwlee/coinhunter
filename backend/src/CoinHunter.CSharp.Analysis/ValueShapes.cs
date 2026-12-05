using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CoinHunter.CSharp.Analysis;

// Check capabilities rather than a catalogue of collection element shapes.
// Recursive source types are visited once; their fields and generic arguments
// must still remain inside synchronous, in-memory capabilities.
internal static class ValueShapes
{
    internal static bool Scalar(ITypeSymbol type) => type.SpecialType is
        SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte or
        SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
        SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double or
        SpecialType.System_Decimal or SpecialType.System_String;
    internal static bool Collection(ITypeSymbol type) => type is INamedTypeSymbol named && CollectionNamespace(named.ContainingNamespace.ToDisplayString());
    internal static bool CollectionNamespace(string name) => name is "System.Collections" or "System.Collections.Generic" or "System.Collections.ObjectModel" or "System.Collections.Specialized";
    internal static bool Tuple(ITypeSymbol type) => type is INamedTypeSymbol { IsTupleType: true } && Allowed(type);
    internal static bool Struct(ITypeSymbol type) => type.TypeKind == TypeKind.Struct && type.DeclaringSyntaxReferences.Length > 0 && Allowed(type);
    internal static bool Value(ITypeSymbol type) => Allowed(type);
    internal static bool Array(ITypeSymbol type) => type is IArrayTypeSymbol && Allowed(type);
    internal static bool Allowed(ITypeSymbol type)
    {
        var pending=new Stack<ITypeSymbol>();pending.Push(type);
        var seen=new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        while(pending.TryPop(out var next))
        {
            if(!seen.Add(next))continue;
            if(Scalar(next) || next.SpecialType is SpecialType.System_Object or SpecialType.System_Void || next.TypeKind==TypeKind.TypeParameter)continue;
            if(next is IArrayTypeSymbol array){pending.Push(array.ElementType);continue;}
            if(next is not INamedTypeSymbol named || named.IsRefLikeType)return false;
            if(named.TypeKind==TypeKind.Enum)continue;
            if(named.IsTupleType){foreach(var field in named.TupleElements)pending.Push(field.Type);continue;}
            if(named.DeclaringSyntaxReferences.Length>0)
            {
                if(named.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Delegate))return false;
                // Declaration types are checked at their own syntax sites. Walking
                // instantiated fields could expand Box<Box<T>> without a bound.
                if(named.ContainingType is not null)pending.Push(named.ContainingType);
                foreach(var argument in named.TypeArguments)pending.Push(argument);
                continue;
            }
            var space=named.ContainingNamespace.ToDisplayString();
            bool data=CollectionNamespace(space) || space=="System" && named.Name is "Nullable" or "ValueTuple" or "Tuple" or "Func" or "Action" or "Predicate" or "Comparison" or "IComparable" or "IEquatable" or "StringComparer";
            if(!data)return false;
            if(named.ContainingType is not null)pending.Push(named.ContainingType);
            foreach(var argument in named.TypeArguments)pending.Push(argument);
        }
        return true;
    }
    internal static int InitializerCount(InitializerExpressionSyntax initializer)
    {
        int count=0;var pending=new Stack<InitializerExpressionSyntax>();pending.Push(initializer);
        while(pending.TryPop(out var next))
            foreach(var expression in next.Expressions)
                if(expression is InitializerExpressionSyntax nested)pending.Push(nested);else count=checked(count+1);
        return count;
    }
}
