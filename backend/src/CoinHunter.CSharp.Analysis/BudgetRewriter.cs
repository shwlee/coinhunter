using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CoinHunter.CSharp.Analysis;

public sealed record GuardSite(string Kind, int Line, int Column);

internal sealed class BudgetRewriter(SemanticModel model, bool foundations = false) : CSharpSyntaxRewriter
{
    public List<GuardSite> Sites { get; } = [];
    private readonly List<(int Start,int Length)> origins=[];
    private T Mark<T>(SyntaxNode original,T generated,string kind) where T:SyntaxNode
    {
        var position=original.GetLocation().GetLineSpan().StartLinePosition;int id=Sites.Count;
        Sites.Add(new(kind,position.Line+1,position.Character+1));origins.Add((original.SpanStart,original.Span.Length));
        return generated.WithAdditionalAnnotations(new SyntaxAnnotation("coinhunter-origin",id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
    internal CoinHunter.Contracts.CSharpSourceMap SourceMap(string source,string sourceHash,SyntaxNode rewritten)
    {
        var ranges=new CoinHunter.Contracts.CSharpOriginRange[Sites.Count];
        foreach(var node in rewritten.GetAnnotatedNodes("coinhunter-origin"))
            foreach(var annotation in node.GetAnnotations("coinhunter-origin"))
            {
                int id=int.Parse(annotation.Data!,System.Globalization.CultureInfo.InvariantCulture);var site=Sites[id];var origin=origins[id];
                if(ranges[id] is not null)throw new InvalidOperationException("Duplicate source origin.");
                ranges[id]=new(id,site.Kind,origin.Start,origin.Length,site.Line,site.Column,node.SpanStart,node.Span.Length);
            }
        if(ranges.Any(range=>range is null))throw new InvalidOperationException("Missing source origin.");
        var generated=rewritten.ToFullString();
        return new(CoinHunter.Contracts.CSharpProfiles.MappingVersion,sourceHash,CoinHunter.Contracts.CSharpArtifactKeys.Hash(System.Text.Encoding.UTF8.GetBytes(generated)),source.Length,generated.Length,ranges);
    }
    private ExpressionSyntax Checked(SyntaxNode node,string name,IEnumerable<ArgumentSyntax> args,IEnumerable<TypeSyntax>? types=null)
    {
        var p=node.GetLocation().GetLineSpan().StartLinePosition;
        var method=name+(types is null?"":"<"+string.Join(",",types.Select(t=>t.ToString()))+">");
        return Mark(node,SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression("global::CoinHunter.CSharp.Analysis.CheckedOperations."+method),
            SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(args.Concat(new[]{
                SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,SyntaxFactory.Literal(p.Line+1))).WithNameColon(SyntaxFactory.NameColon("__line")),
                SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,SyntaxFactory.Literal(p.Character+1))).WithNameColon(SyntaxFactory.NameColon("__column"))})))),"checked-"+name);
    }
    public override SyntaxNode? VisitArrayCreationExpression(ArrayCreationExpressionSyntax node)
    {
        var rewritten=(ArrayCreationExpressionSyntax)base.VisitArrayCreationExpression(node)!;
        var type=(IArrayTypeSymbol)model.GetTypeInfo(node).Type!;
        if(rewritten.Initializer is not null)return WrapInitializer(node,rewritten,ValueShapes.InitializerCount(rewritten.Initializer),type.ElementType);
        if(rewritten.Type.RankSpecifiers[0].Sizes[0] is OmittedArraySizeExpressionSyntax)return rewritten;
        var rank=rewritten.Type.RankSpecifiers[0];
        if(type.Rank > 1)
            return Checked(node,"CreateArray"+type.Rank,rank.Sizes.Select(size=>SyntaxFactory.Argument(SyntaxFactory.CastExpression(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.LongKeyword)),SyntaxFactory.ParenthesizedExpression(size)))),[SyntaxFactory.ParseTypeName(type.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))]);
        return rewritten.WithType(rewritten.Type.WithRankSpecifiers(rewritten.Type.RankSpecifiers.Replace(rank,rank.WithSizes(SyntaxFactory.SingletonSeparatedList(Checked(node,"ArrayLength",[SyntaxFactory.Argument(rank.Sizes[0])],[SyntaxFactory.ParseTypeName(type.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))]))))));
    }
    private static LiteralExpressionSyntax Number(int value)=>SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,SyntaxFactory.Literal(value));
    private ExpressionSyntax WrapInitializer(SyntaxNode node,ExpressionSyntax array,int count,ITypeSymbol element)=>SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(Checked(node,"AllowArrayAllocation",[SyntaxFactory.Argument(Number(count))],[SyntaxFactory.ParseTypeName(element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))]),array,SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)));
    public override SyntaxNode? VisitImplicitArrayCreationExpression(ImplicitArrayCreationExpressionSyntax node)
    {
        var rewritten=(ImplicitArrayCreationExpressionSyntax)base.VisitImplicitArrayCreationExpression(node)!;
        return WrapInitializer(node,rewritten,ValueShapes.InitializerCount(rewritten.Initializer),((IArrayTypeSymbol)model.GetTypeInfo(node).Type!).ElementType);
    }
    public override SyntaxNode? VisitInitializerExpression(InitializerExpressionSyntax node)
    {
        var rewritten=(InitializerExpressionSyntax)base.VisitInitializerExpression(node)!;
        if(!node.IsKind(SyntaxKind.ArrayInitializerExpression)||node.Parent is not EqualsValueClauseSyntax)return rewritten;
        var info=model.GetTypeInfo(node);var type=(IArrayTypeSymbol)(info.ConvertedType??info.Type)!;
        var array=SyntaxFactory.ArrayCreationExpression((ArrayTypeSyntax)SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),rewritten);
        return WrapInitializer(node,array,ValueShapes.InitializerCount(rewritten),type.ElementType);
    }
    public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
    {
        var rewritten=(ObjectCreationExpressionSyntax)base.VisitObjectCreationExpression(node)!;
        var method=(IMethodSymbol)model.GetSymbolInfo(node).Symbol!;
        var type=method.ContainingType;
        if(type.ContainingNamespace.ToDisplayString()!="System.Collections.Generic")
        {
            if(foundations&&type.TypeKind==TypeKind.Class&&type.DeclaringSyntaxReferences.Length>0)
            {
                long fields=type.GetMembers().OfType<IFieldSymbol>().Count(field=>!field.IsStatic);
                return SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(Checked(node,"AllowObjectAllocation",[SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,SyntaxFactory.Literal(64L+fields*512L)))]),rewritten,SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)));
            }
            return rewritten;
        }
        var types=CollectionTypes(type);
        return Checked(node,"Create"+type.Name,rewritten.ArgumentList!.Arguments,types);
    }
    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        var rewritten=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
        var method=(IMethodSymbol)model.GetSymbolInfo(node).Symbol!;
        var type=method.ContainingType;
        if(PlayerDebugSdk.IsPrint(method))return Checked(node,"DebugPrint",rewritten.ArgumentList.Arguments,[SyntaxFactory.ParseTypeName(method.Parameters[0].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))]);
        if(type.ContainingNamespace.ToDisplayString()!="System.Collections.Generic")return rewritten;
        var key=type.Name+method.Name;
        if(key is not ("ListAdd" or "ListContains" or "ListIndexOf" or "ListRemove" or "ListRemoveAt" or "QueueEnqueue" or "QueueContains" or "HashSetAdd" or "DictionaryAdd" or "PriorityQueueEnqueue"))return rewritten;
        var member=(MemberAccessExpressionSyntax)rewritten.Expression;
        return Checked(node,key,new[]{SyntaxFactory.Argument(member.Expression)}.Concat(rewritten.ArgumentList.Arguments),CollectionTypes(type));
    }
    private static TypeSyntax[]? CollectionTypes(INamedTypeSymbol type) => type.Name == "HashSet" || type.TypeArguments.All(argument=>argument.SpecialType==SpecialType.System_Int32) ? null :
        [SyntaxFactory.ParseTypeName(type.TypeArguments[type.Name=="Dictionary"?1:0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))];
    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        var rewritten=(BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
        if(model.GetConstantValue(node).HasValue)return rewritten;
        return node.IsKind(SyntaxKind.AddExpression)&&model.GetTypeInfo(node).Type?.SpecialType==SpecialType.System_String
            ? Checked(node,"StringConcat",[SyntaxFactory.Argument(rewritten.Left),SyntaxFactory.Argument(rewritten.Right)],new[]{node.Left,node.Right}.Select(e=>SyntaxFactory.ParseTypeName((model.GetTypeInfo(e).Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))??"string"))) : rewritten;
    }
    private BlockSyntax Guard(SyntaxNode original, StatementSyntax statement)
    {
        var p = original.GetLocation().GetLineSpan().StartLinePosition;
        var check = SyntaxFactory.ParseStatement($"global::CoinHunter.CSharp.Analysis.BudgetGuard.Poll({p.Line + 1},{p.Character + 1});");
        return Mark(original,statement is BlockSyntax block ? block.WithStatements(block.Statements.Insert(0, check)) : SyntaxFactory.Block(check, statement),original.Kind().ToString());
    }
    private BlockSyntax Member(SyntaxNode original,BlockSyntax body)
    {
        var p=original.GetLocation().GetLineSpan().StartLinePosition;
        var enter=SyntaxFactory.ParseStatement($"global::CoinHunter.CSharp.Analysis.BudgetGuard.EnterMember({p.Line+1},{p.Character+1});");
        var exit=SyntaxFactory.ParseStatement("global::CoinHunter.CSharp.Analysis.BudgetGuard.ExitMember();");
        return Mark(original,SyntaxFactory.Block(enter,SyntaxFactory.TryStatement(body,default,SyntaxFactory.FinallyClause(SyntaxFactory.Block(exit)))),original.Kind().ToString());
    }
    private static BlockSyntax Body(ExpressionSyntax expression,bool returnsVoid) => SyntaxFactory.Block(expression is ThrowExpressionSyntax thrown ? SyntaxFactory.ThrowStatement(thrown.Expression) : returnsVoid ? SyntaxFactory.ExpressionStatement(expression) : SyntaxFactory.ReturnStatement(expression));
    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var rewritten = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        var body = rewritten.Body;
        if (body is null)
        {
            body = Body(rewritten.ExpressionBody!.Expression,model.GetDeclaredSymbol(node)!.ReturnsVoid);
        }
        return rewritten.WithBody(foundations?Member(node,body):Guard(node, body)).WithExpressionBody(null).WithSemicolonToken(default);
    }
    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        var rewritten=(ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
        if(!foundations)return rewritten;
        return rewritten.WithBody(Member(node,rewritten.Body??Body(rewritten.ExpressionBody!.Expression,true))).WithExpressionBody(null).WithSemicolonToken(default);
    }
    public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node)
    {
        var rewritten=(AccessorDeclarationSyntax)base.VisitAccessorDeclaration(node)!;
        if(!foundations||rewritten.Body is null&&rewritten.ExpressionBody is null)return rewritten;
        var symbol=(IMethodSymbol)model.GetDeclaredSymbol(node)!;
        return rewritten.WithBody(Member(node,rewritten.Body??Body(rewritten.ExpressionBody!.Expression,symbol.ReturnsVoid))).WithExpressionBody(null).WithSemicolonToken(default);
    }
    public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
    {
        var rewritten=(PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node)!;
        if(!foundations||rewritten.ExpressionBody is null)return rewritten;
        var getter=SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration).WithBody(Member(node,Body(rewritten.ExpressionBody.Expression,false)));
        return rewritten.WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.SingletonList(getter))).WithExpressionBody(null).WithSemicolonToken(default);
    }
    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        var rewritten=(LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
        if(!foundations)return rewritten;
        return rewritten.WithBody(Member(node,rewritten.Body??Body(rewritten.ExpressionBody!.Expression,model.GetDeclaredSymbol(node)!.ReturnsVoid))).WithExpressionBody(null).WithSemicolonToken(default);
    }
    private bool ReturnsVoid(AnonymousFunctionExpressionSyntax node)=>((IMethodSymbol?)model.GetSymbolInfo(node).Symbol??throw new InvalidOperationException("Callback symbol unavailable.")).ReturnsVoid;
    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        var rewritten=(SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
        return !foundations?rewritten:rewritten.WithBody(Member(node,rewritten.Body as BlockSyntax??Body((ExpressionSyntax)rewritten.Body,ReturnsVoid(node))));
    }
    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        var rewritten=(ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
        return !foundations?rewritten:rewritten.WithBody(Member(node,rewritten.Body as BlockSyntax??Body((ExpressionSyntax)rewritten.Body,ReturnsVoid(node))));
    }
    public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
    {
        var rewritten=(AnonymousMethodExpressionSyntax)base.VisitAnonymousMethodExpression(node)!;
        return !foundations?rewritten:rewritten.WithBlock(Member(node,rewritten.Block));
    }
    public override SyntaxNode? VisitGotoStatement(GotoStatementSyntax node)
    {
        var rewritten=(GotoStatementSyntax)base.VisitGotoStatement(node)!;
        return !foundations?rewritten:Guard(node,rewritten);
    }
    public override SyntaxNode? VisitCatchClause(CatchClauseSyntax node)
    {
        var rewritten=(CatchClauseSyntax)base.VisitCatchClause(node)!;
        if(!foundations)return rewritten;
        var identifier=rewritten.Declaration?.Identifier??default;
        if(identifier.IsKind(SyntaxKind.None))identifier=SyntaxFactory.Identifier("__ch_error_"+node.SpanStart);
        if(string.IsNullOrEmpty(identifier.ValueText))identifier=SyntaxFactory.Identifier("__ch_error_"+node.SpanStart);
        var declaration=rewritten.Declaration??SyntaxFactory.CatchDeclaration(SyntaxFactory.ParseTypeName("global::System.Exception"));
        declaration=declaration.WithIdentifier(identifier);
        ExpressionSyntax filter=SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression("global::CoinHunter.CSharp.Analysis.BudgetGuard.ShouldHandleUserException"),SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(SyntaxFactory.IdentifierName(identifier)))));
        if(rewritten.Filter is not null)filter=SyntaxFactory.BinaryExpression(SyntaxKind.LogicalAndExpression,filter,SyntaxFactory.ParenthesizedExpression(rewritten.Filter.FilterExpression));
        return rewritten.WithDeclaration(declaration).WithFilter(SyntaxFactory.CatchFilterClause(filter)).WithBlock(Guard(node,rewritten.Block));
    }
    public override SyntaxNode? VisitFinallyClause(FinallyClauseSyntax node)
    {
        var rewritten=(FinallyClauseSyntax)base.VisitFinallyClause(node)!;
        if(!foundations)return rewritten;
        var p=node.GetLocation().GetLineSpan().StartLinePosition;
        var check=SyntaxFactory.ParseStatement($"global::CoinHunter.CSharp.Analysis.BudgetGuard.CheckFinally({p.Line+1},{p.Character+1});");
        var exit=SyntaxFactory.ParseStatement("global::CoinHunter.CSharp.Analysis.BudgetGuard.ExitFinally();");
        return rewritten.WithBlock(Mark(node,SyntaxFactory.Block(check,SyntaxFactory.TryStatement(rewritten.Block,default,SyntaxFactory.FinallyClause(SyntaxFactory.Block(exit)))),node.Kind().ToString()));
    }
    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var r = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return r.WithStatement(Guard(node, r.Statement));
    }
    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var r = (ForStatementSyntax)base.VisitForStatement(node)!;
        return r.WithStatement(Guard(node, r.Statement));
    }
    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var r = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return r.WithStatement(Guard(node, r.Statement));
    }
    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        var r = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
        return r.WithStatement(Guard(node, r.Statement));
    }
}
