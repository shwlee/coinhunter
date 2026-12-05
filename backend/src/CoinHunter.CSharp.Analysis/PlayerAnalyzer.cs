using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CoinHunter.Contracts;

namespace CoinHunter.CSharp.Analysis;

public sealed record PolicyDiagnostic(string Code, string Message, int Line, int Column)
{
    public string Severity { get; init; } = "error";
    public string Category { get; init; } = "unsupported";
}
public sealed record AnalysisResult(string SourceHash, string Profile, bool StaticPassed, bool ExecutionAllowed, IReadOnlyList<PolicyDiagnostic> Diagnostics)
{
    public bool CompilationChecked { get; init; }
    public bool PolicyChecked { get; init; }
    public string PolicyVersion => "authoring-policy-v1";
    public string AnalyzerVersion => "c1-9";
    public string RuntimeVersion => Environment.Version.ToString();
    public string RoslynVersion => typeof(CSharpCompilation).Assembly.GetName().Version!.ToString();
    public CSharpInspectionReport Inspection => new CSharpInspectionReport(CSharpProfiles.InspectionVersion, Profile,
        Diagnostics.Any(d => d.Code == "AX001") ? "failed" : CompilationChecked ? "passed" : "not-run",
        Diagnostics.Any(d => d.Category == "essential" && d.Severity == "error") ? "failed" : !PolicyChecked ? "not-run" : "passed",
        StaticPassed ? "supported" : PolicyChecked||Diagnostics.Any(d=>d.Category=="unsupported") ? "unsupported" : "not-run", "not-run",
        !StaticPassed ? "blocked" : Profile==CSharpProfiles.Policy ? "requires-preflight" : Profile == CSharpProfiles.Foundations ? "requires-reset-support" : "current-policy-required",
        Diagnostics.Select(d => new CSharpInspectionDiagnostic(d.Code, d.Severity, d.Category, d.Message, d.Line, d.Column)).ToArray()).Bounded();
}

// Candidate profile only. No user assembly is emitted, loaded or executed here.
public static class PlayerAnalyzer
{
    public const string Profile = "csharp-restricted-c1-v5";
    private static readonly HashSet<string> Syntax = new(StringComparer.Ordinal)
    {
        "CompilationUnit", "UsingDirective", "NameEquals", "QualifiedName", "AliasQualifiedName", "IdentifierName", "GenericName", "TypeArgumentList",
        "ClassDeclaration", "StructDeclaration", "FieldDeclaration", "VariableDeclaration", "VariableDeclarator", "EqualsValueClause", "MethodDeclaration", "ArrowExpressionClause",
        "TupleType", "TupleElement", "TupleExpression", "DeclarationExpression", "ParenthesizedVariableDesignation", "SingleVariableDesignation", "DefaultExpression", "DefaultLiteralExpression", "ObjectInitializerExpression",
        "ParameterList", "Parameter", "PredefinedType", "ArrayType", "ArrayRankSpecifier", "OmittedArraySizeExpression",
        "Block", "LocalDeclarationStatement", "ExpressionStatement", "ReturnStatement", "IfStatement", "ElseClause", "ForStatement", "WhileStatement", "DoStatement",
        "BreakStatement", "ContinueStatement", "EmptyStatement", "ForEachStatement", "SwitchStatement", "SwitchSection", "CaseSwitchLabel", "DefaultSwitchLabel",
        "NumericLiteralExpression", "StringLiteralExpression", "CharacterLiteralExpression", "TrueLiteralExpression", "FalseLiteralExpression", "NullLiteralExpression",
        "ParenthesizedExpression", "ThisExpression", "InvocationExpression", "ArgumentList", "Argument", "NameColon", "SimpleMemberAccessExpression",
        "ElementAccessExpression", "BracketedArgumentList", "ObjectCreationExpression", "ArrayCreationExpression", "ImplicitArrayCreationExpression", "ArrayInitializerExpression",
        "AddExpression", "SubtractExpression", "MultiplyExpression", "DivideExpression", "ModuloExpression", "LeftShiftExpression", "RightShiftExpression",
        "BitwiseAndExpression", "BitwiseOrExpression", "ExclusiveOrExpression", "LogicalAndExpression", "LogicalOrExpression", "EqualsExpression", "NotEqualsExpression",
        "LessThanExpression", "LessThanOrEqualExpression", "GreaterThanExpression", "GreaterThanOrEqualExpression", "ConditionalExpression", "CoalesceExpression",
        "SimpleAssignmentExpression", "AddAssignmentExpression", "SubtractAssignmentExpression", "MultiplyAssignmentExpression", "DivideAssignmentExpression", "ModuloAssignmentExpression",
        "PreIncrementExpression", "PreDecrementExpression", "PostIncrementExpression", "PostDecrementExpression", "UnaryPlusExpression", "UnaryMinusExpression", "LogicalNotExpression", "BitwiseNotExpression", "CastExpression"
    };
    private static readonly HashSet<string> FoundationSyntax = new(StringComparer.Ordinal)
    {
        "ConstructorDeclaration", "PropertyDeclaration", "AccessorList", "GetAccessorDeclaration", "SetAccessorDeclaration",
        "SimpleLambdaExpression", "ParenthesizedLambdaExpression", "AnonymousMethodExpression", "LocalFunctionStatement",
        "TryStatement", "CatchClause", "CatchDeclaration", "CatchFilterClause", "FinallyClause", "ThrowStatement", "ThrowExpression",
        "GotoStatement", "GotoCaseStatement", "GotoDefaultStatement", "LabeledStatement",
        "IsExpression", "IsPatternExpression", "DeclarationPattern", "ConstantPattern", "NotPattern", "ParenthesizedPattern"
    };
    internal static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        // Only the host runtime's fixed core/collection metadata. No submitted paths or dependencies.
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var names = new[] { "System.Private.CoreLib.dll", "System.Runtime.dll", "System.Collections.dll" };
        return names.Select(name => MetadataReference.CreateFromFile(Path.Combine(runtimeDirectory, name))).ToArray();
    });
    private static bool Scalar(ITypeSymbol type) => ValueShapes.Scalar(type);
    private static bool Collection(ITypeSymbol type) => ValueShapes.Collection(type);
    private static bool AllowedType(ITypeSymbol type) => ValueShapes.Allowed(type);
    private static bool SourceClass(ITypeSymbol type, SyntaxTree tree) => type is INamedTypeSymbol { TypeKind: TypeKind.Class, Arity: 0 } named &&
        named.DeclaringSyntaxReferences.Length == 1 && named.DeclaringSyntaxReferences[0].SyntaxTree == tree &&
        named.DeclaringSyntaxReferences[0].GetSyntax() is ClassDeclarationSyntax declaration && declaration.BaseList is null && declaration.TypeParameterList is null && declaration.ParameterList is null;
    private static bool ExceptionType(ITypeSymbol type) => type.ContainingNamespace?.ToDisplayString() == "System" && type.Name is "Exception" or "InvalidOperationException" or "ArgumentException" or "ArgumentOutOfRangeException" or "IndexOutOfRangeException";
    private static bool Callback(ITypeSymbol type, SyntaxTree tree) => type is INamedTypeSymbol named && named.ContainingNamespace.ToDisplayString() == "System" &&
        named.Name is "Func" or "Action" && named.TypeArguments.Length <= 4 && named.TypeArguments.All(t => ValueShapes.Value(t) || SourceClass(t, tree));
    private static bool FoundationType(ITypeSymbol type, SyntaxTree tree) => AllowedType(type) || SourceClass(type, tree) || Callback(type, tree) || ExceptionType(type);
    private static bool EssentialNamespace(INamespaceOrTypeSymbol? symbol)
    {
        var name = symbol?.ToDisplayString() ?? "";
        return new[] { "System.IO", "System.Net", "System.Threading", "System.Reflection", "System.Diagnostics.Process", "System.Environment", "System.Runtime.InteropServices", "System.Runtime.CompilerServices.Unsafe" }
            .Any(prefix => name == prefix || name.StartsWith(prefix + ".", StringComparison.Ordinal));
    }
    private static bool Api(IMethodSymbol method, bool foundations = false, SyntaxTree? tree = null)
    {
        if(PlayerDebugSdk.IsPrint(method))return true;
        var type = method.ContainingType;
        if (foundations && method.MethodKind == MethodKind.Constructor && ExceptionType(type)) return method.Parameters.All(p => Scalar(p.Type) || ExceptionType(p.Type));
        if (foundations && method.MethodKind == MethodKind.DelegateInvoke && Callback(type, tree!)) return true;
        if (method.MethodKind == MethodKind.Constructor && ValueShapes.Struct(type)) return method.IsImplicitlyDeclared && method.Parameters.Length == 0;
        if (type.SpecialType == SpecialType.System_Array) return method.Name == "GetLength" && method.Parameters.Length == 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_Int32;
        if (type.ToDisplayString() == "System.Math") return method.Name is "Abs" or "Min" or "Max" or "Clamp" or "Sqrt" or "Pow" or "Floor" or "Ceiling" && method.Parameters.All(p => Scalar(p.Type));
        if (!Collection(type)) return false;
        if (method.MethodKind == MethodKind.Constructor) return method.Parameters.Length == 0 || method.Parameters.Length == 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_Int32;
        if (method.Parameters.Any(p => p.RefKind != RefKind.None || !ValueShapes.Value(p.Type))) return false;
        if ((type.Name is "List" or "Queue") && type.TypeArguments[0].SpecialType != SpecialType.System_Int32 && (method.Name is "Contains" or "IndexOf" or "Remove")) return false;
        return (type.Name, method.Name) switch
        {
            ("Queue", "Enqueue" or "Dequeue" or "Peek" or "Clear" or "Contains") => true,
            ("List", "Add" or "Remove" or "RemoveAt" or "Clear" or "Contains" or "IndexOf") => true,
            ("HashSet", "Add" or "Remove" or "Clear" or "Contains") => true,
            ("Dictionary", "Add" or "Remove" or "Clear" or "ContainsKey") => true,
            ("PriorityQueue", "Enqueue" or "Dequeue" or "Peek" or "Clear") => true,
            _ => false
        };
    }
    public static AnalysisResult Analyze(string source, CancellationToken cancellationToken = default, string profile = Profile)
    {
        if (!CSharpProfiles.Known(profile)) throw new ArgumentException("Unknown C# analysis profile.");
        bool foundations = CSharpProfiles.Resettable(profile);
        bool compilationChecked = false;
        bool policyChecked = false;
        var diagnostics = new List<PolicyDiagnostic>();
        void Add(string code, string message, Location location, string? category = null, string severity = "error")
        {
            var p = location.GetLineSpan().StartLinePosition;
            diagnostics.Add(new(code, message, p.Line + 1, p.Character + 1) { Severity = severity, Category = category ?? (code == "AX001" ? "syntax" : code is "AR004" or "AR005" or "AR006" or "AR007" or "AR008" or "AR013" ? "essential" : "unsupported") });
        }
        bool HasErrors() => diagnostics.Any(d => d.Severity == "error");
        AnalysisResult Result() => new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant(), profile,
            !HasErrors(), false, diagnostics.Distinct().OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Code).ToArray()) { CompilationChecked = compilationChecked,PolicyChecked=policyChecked };
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: cancellationToken);
        foreach (var error in tree.GetDiagnostics(cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)) Add("AX001", error.GetMessage(), error.Location);
        if (diagnostics.Count != 0) return Result();
        var root = tree.GetRoot(cancellationToken);
        foreach(var token in root.DescendantTokens().Where(t=>t.IsKind(SyntaxKind.IdentifierToken)&&t.ValueText.StartsWith("__ch_",StringComparison.Ordinal)))
            Add("AR007","__ch_ 접두어는 실행 변환용 예약 식별자입니다.",token.GetLocation());
        foreach (var trivia in root.DescendantTrivia().Where(t => t.IsDirective)) Add("AP001", "전처리 지시문은 지원하지 않습니다.", trivia.GetLocation());
        foreach (var node in root.DescendantNodesAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = node switch { TryStatementSyntax => "AR011", GotoStatementSyntax => "AR010", AwaitExpressionSyntax => "AR004", _ => "AP001" };
            if (!Syntax.Contains(node.Kind().ToString()) && !(foundations && FoundationSyntax.Contains(node.Kind().ToString()))) Add(code, "허용 프로필에 없는 구문: " + node.Kind(), node.GetLocation());
            if (node is DestructorDeclarationSyntax) Add("AR004", "호출 밖에서 실행되는 사용자 finalizer는 금지됩니다.", node.GetLocation());
            foreach (var token in node.ChildTokens())
                if (token.IsKind(SyntaxKind.StaticKeyword) && node is not UsingDirectiveSyntax && !foundations) Add("AR003", "사용자 static 선언은 금지됩니다.", token.GetLocation());
                else if (token.IsKind(SyntaxKind.AsyncKeyword)) Add("AR004", "비동기 실행은 금지됩니다.", token.GetLocation());
                else if (token.Kind() is SyntaxKind.VirtualKeyword or SyntaxKind.OverrideKeyword or SyntaxKind.AbstractKeyword or SyntaxKind.UnsafeKeyword or SyntaxKind.ExternKeyword or SyntaxKind.PartialKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword || token.IsKind(SyntaxKind.InKeyword) && node is ParameterSyntax)
                    Add("AP001", "허용 프로필에 없는 선언 한정자입니다.", token.GetLocation());
        }
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
        var playerSyntax = classes.FirstOrDefault(declaration => declaration.Identifier.ValueText == "Player" && declaration.Parent == root);
        if (playerSyntax is null || classes.Count(declaration => declaration.Identifier.ValueText == "Player" && declaration.Parent == root) != 1 || !foundations && classes.Length != 1 || classes.Any(declaration => declaration.TypeParameterList is not null || declaration.BaseList is not null || declaration.ParameterList is not null))
            Add("AR013", "전역 Player 클래스 하나가 필요하며 상속/제네릭 클래스는 지원하지 않습니다.", root.GetLocation(),playerSyntax is null||classes.Count(declaration=>declaration.Identifier.ValueText=="Player"&&declaration.Parent==root)!=1?"essential":"unsupported");
        foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            if (declaration.Identifier.ValueText is "CoinHunter" or "System") Add("AR007", "타입 이름 "+declaration.Identifier.ValueText+"은 실행기 예약 이름입니다. 다른 타입 이름을 사용하세요.", declaration.Identifier.GetLocation());
        if (diagnostics.Count != 0) return Result();
        var compilation = CSharpCompilation.Create("Candidate", [tree,PlayerDebugSdk.Tree], References.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: false));
        foreach (var error in compilation.GetDiagnostics(cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)) Add("AX001", error.GetMessage(), error.Location);
        compilationChecked = true;
        if (diagnostics.Count != 0) return Result();
        policyChecked = true;
        var model = compilation.GetSemanticModel(tree);
        var player = (INamedTypeSymbol)model.GetDeclaredSymbol(playerSyntax!, cancellationToken)!;
        foreach (var declaration in root.DescendantNodes().OfType<StructDeclarationSyntax>())
            if (!ValueShapes.Struct(model.GetDeclaredSymbol(declaration, cancellationToken)!)) Add("AP001", "struct는 기본 타입의 인스턴스 필드 1~32개만 허용하며 생성자·속성·메서드·필드 초기화·상속은 지원하지 않습니다.", declaration.GetLocation());
        if (player.DeclaredAccessibility != Accessibility.Public) Add("AR013", "Player 클래스는 public이어야 합니다.", playerSyntax!.GetLocation());
        bool Own(ISymbol s) => SymbolEqualityComparer.Default.Equals(s.ContainingType, player) || foundations && s.Locations.Any(location => location.SourceTree == tree);
        bool TypeAllowed(ITypeSymbol type) => foundations ? FoundationType(type, tree) : AllowedType(type);
        var methods = (foundations ? root.DescendantNodes().OfType<MethodDeclarationSyntax>() : playerSyntax!.Members.OfType<MethodDeclarationSyntax>()).Select(m => (Syntax: m, Symbol: model.GetDeclaredSymbol(m, cancellationToken)!)).ToArray();
        foreach (var (name, returns, parameters) in new[] { ("Initialize", "void", new[] { "int", "int", "int" }), ("GetName", "string", Array.Empty<string>()), ("MoveNext", "int", new[] { "int[]", "int", "int[]" }) })
        {
            var matches = methods.Where(m => m.Symbol.Name == name && SymbolEqualityComparer.Default.Equals(m.Symbol.ContainingType, player)).ToArray();
            if (matches.Length != 1 || matches[0].Symbol.DeclaredAccessibility != Accessibility.Public || matches[0].Symbol.IsStatic || matches[0].Symbol.ReturnType.ToDisplayString() != returns || !matches[0].Symbol.Parameters.Select(p => p.Type.ToDisplayString()).SequenceEqual(parameters))
                Add("AR013", "필수 서명을 확인하세요: " + name, playerSyntax!.GetLocation());
        }
        var edges = new Dictionary<ISymbol, HashSet<ISymbol>>(SymbolEqualityComparer.Default);
        foreach (var m in methods) edges[m.Symbol] = new(SymbolEqualityComparer.Default);
        foreach (var node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(node is InitializerExpressionSyntax direct && direct.IsKind(SyntaxKind.ArrayInitializerExpression) && direct.Parent is EqualsValueClauseSyntax && ValueShapes.InitializerCount(direct)>CheckedOperations.MaxArrayElements)Add("AP001","배열 초기화 요소 한도를 넘었습니다.",node.GetLocation());
            if(node is LiteralExpressionSyntax literal&&literal.IsKind(SyntaxKind.StringLiteralExpression)&&literal.Token.ValueText.Length>CheckedOperations.MaxStringCharacters)Add("AP001","문자열 길이 한도를 넘었습니다.",node.GetLocation());
            if(node is BinaryExpressionSyntax constant&&model.GetConstantValue(constant,cancellationToken) is {HasValue:true,Value:string value}&&value.Length>CheckedOperations.MaxStringCharacters)Add("AP001","상수 문자열 길이 한도를 넘었습니다.",node.GetLocation());
            if(node is AssignmentExpressionSyntax append&&append.IsKind(SyntaxKind.AddAssignmentExpression)&&model.GetTypeInfo(append.Left,cancellationToken).Type?.SpecialType==SpecialType.System_String)Add("AP001","문자열 += 대신 s = s + value 형태를 사용하세요.",node.GetLocation());
            if(node is BinaryExpressionSyntax concat&&concat.IsKind(SyntaxKind.AddExpression)&&model.GetTypeInfo(concat,cancellationToken).Type?.SpecialType==SpecialType.System_String && new[]{concat.Left,concat.Right}.Any(e=>model.GetTypeInfo(e,cancellationToken).Type is { } t&&!Scalar(t)))Add("AP001","문자열 연결에는 기본 스칼라 값만 사용할 수 있습니다.",node.GetLocation());
            // Check semantic types in expressions as well as declarations. A
            // cast/alias/foreach must not turn a rejected dynamic type into an
            // unbound member/indexer that silently skips the symbol checks.
            if(node is ExpressionSyntax expression && model.GetTypeInfo(expression,cancellationToken).Type?.TypeKind==TypeKind.Dynamic)
                Add("AP001","동적 타입과 동적 접근은 지원하지 않습니다.",node.GetLocation());
            if(node is TupleExpressionSyntax tuple && model.GetTypeInfo(tuple,cancellationToken).Type is { } tupleType && !ValueShapes.Tuple(tupleType))
                Add("AP001","tuple은 기본 타입 요소 2~7개만 지원합니다.",tuple.GetLocation());
            if(node is SingleVariableDesignationSyntax designation && model.GetDeclaredSymbol(designation,cancellationToken) is ILocalSymbol local && !TypeAllowed(local.Type))
                Add("AR002","허용되지 않은 분해 변수 타입입니다.",designation.GetLocation());
            if(node is CastExpressionSyntax cast && model.GetTypeInfo(cast.Type,cancellationToken).Type is { } castType && castType.TypeKind!=TypeKind.Dynamic && !TypeAllowed(castType) && castType.SpecialType is not (SpecialType.System_UInt32 or SpecialType.System_UInt64))
                Add("AR002","허용되지 않은 캐스트 대상 타입입니다.",cast.Type.GetLocation());
            if(node is ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax)
            {
                if(model.GetTypeInfo(node,cancellationToken).Type is not IArrayTypeSymbol a || !ValueShapes.Array(a)) Add("AP001","배열은 승인된 값 요소·최대 4차원·중첩 깊이 8까지만 지원합니다.",node.GetLocation());
                var initializer=node is ArrayCreationExpressionSyntax ac ? ac.Initializer : ((ImplicitArrayCreationExpressionSyntax)node).Initializer;
                if(initializer is not null && ValueShapes.InitializerCount(initializer)>CheckedOperations.MaxArrayElements) Add("AP001","배열 초기화 요소 한도를 넘었습니다.",node.GetLocation());
                if(node is ArrayCreationExpressionSyntax sized)
                    foreach(var size in sized.Type.RankSpecifiers.SelectMany(r=>r.Sizes))
                        if(model.GetConstantValue(size,cancellationToken) is {HasValue:true,Value:{ } n} && n is int or long or uint or ulong && Convert.ToDecimal(n)>CheckedOperations.MaxArrayElements)Add("AP001","단일 배열 요소 한도는 "+CheckedOperations.MaxArrayElements+"개입니다.",size.GetLocation());
            }
            if(node is ElementAccessExpressionSyntax element && model.GetSymbolInfo(element,cancellationToken).Symbol is IPropertySymbol prop && prop.ContainingType.Name=="Dictionary")
            {
                SyntaxNode target=element;while(target.Parent is ParenthesizedExpressionSyntax)target=target.Parent;
                if(target.Parent is AssignmentExpressionSyntax assignment && assignment.Left==target || target.Parent?.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                    Add("AP001","사전 인덱서 변경은 미지원입니다. 추가는 Add 메서드를 사용하세요.",element.GetLocation());
            }
            if (node is VariableDeclarationSyntax variable && model.GetTypeInfo(variable.Type, cancellationToken).Type is { } variableType && !TypeAllowed(variableType)) Add("AR002", "허용되지 않은 변수/필드 타입입니다.", node.GetLocation(), EssentialNamespace(variableType) ? "essential" : null);
            if (node is ParameterSyntax parameter && parameter.Type is { } pt && model.GetTypeInfo(pt, cancellationToken).Type is { } parameterType && !TypeAllowed(parameterType)) Add("AR002", "허용되지 않은 매개변수 타입입니다.", node.GetLocation());
            if (node is MethodDeclarationSyntax declaration && !TypeAllowed(model.GetDeclaredSymbol(declaration, cancellationToken)!.ReturnType)) Add("AR002", "허용되지 않은 반환 타입입니다.", node.GetLocation());
            if (foundations && node is PropertyDeclarationSyntax propertyDeclaration && !TypeAllowed(model.GetDeclaredSymbol(propertyDeclaration,cancellationToken)!.Type)) Add("AR002", "지원하지 않는 속성 타입입니다.", node.GetLocation());
            if(foundations&&node is CatchDeclarationSyntax caught&&model.GetTypeInfo(caught.Type,cancellationToken).Type is { } caughtType&&!ExceptionType(caughtType))Add("AP001","내부 후보에서 지원하지 않는 예외 타입입니다.",node.GetLocation());
            if (node is ForEachStatementSyntax loop && model.GetTypeInfo(loop.Expression, cancellationToken).Type is not IArrayTypeSymbol) Add("AP001", "foreach는 배열에만 허용됩니다.", node.GetLocation());
            if(node is ForEachStatementSyntax iteration && model.GetTypeInfo(iteration.Type,cancellationToken).Type is { } iterationType)
            {
                if(iterationType.TypeKind==TypeKind.Dynamic)Add("AP001","동적 foreach 변수는 지원하지 않습니다.",iteration.Type.GetLocation());
                else if(!TypeAllowed(iterationType))Add("AR002","허용되지 않은 foreach 변수 타입입니다.",iteration.Type.GetLocation());
            }
            if (node is InvocationExpressionSyntax or ObjectCreationExpressionSyntax)
            {
                var target = model.GetSymbolInfo(node, cancellationToken).Symbol as IMethodSymbol;
                if (target is null) { Add("AP001", "호출 대상을 확정할 수 없습니다.", node.GetLocation()); continue; }
                if(node is ObjectCreationExpressionSyntax created && Collection(target.ContainingType) && created.ArgumentList?.Arguments.Count==1 && model.GetConstantValue(created.ArgumentList.Arguments[0].Expression,cancellationToken) is {HasValue:true,Value:int capacity} && capacity>CheckedOperations.MaxCollectionCount)
                    Add("AP001","컬렉션 용량 한도는 "+CheckedOperations.MaxCollectionCount+"개입니다.",created.GetLocation());
                if (Own(target) && target.MethodKind == MethodKind.Ordinary)
                {
                    var ownerSyntax = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                    if (ownerSyntax is null && !foundations) Add("AP001", "필드 초기화에서 사용자 메서드 호출은 지원하지 않습니다.", node.GetLocation());
                    else if (ownerSyntax is not null) edges[model.GetDeclaredSymbol(ownerSyntax, cancellationToken)!].Add(target.OriginalDefinition);
                }
                else if (foundations && Own(target) && target.MethodKind is MethodKind.Constructor or MethodKind.LocalFunction) { }
                else if (!Api(target, foundations, tree)) Add("AR002", "승인되지 않은 메서드/생성자: " + target.Name, node.GetLocation(), EssentialNamespace(target.ContainingType) ? "essential" : null);
            }
            if (node is SimpleNameSyntax simple && model.GetSymbolInfo(simple, cancellationToken).Symbol is { } symbol)
            {
                if(foundations&&symbol.ContainingType is { } declaring&&EssentialNamespace(declaring))Add("AR008","외부 접근·환경·실행 제어 기능은 금지됩니다.",node.GetLocation(),"essential");
                if(foundations&&symbol is IMethodSymbol referenced&&!Own(referenced))
                {
                    SyntaxNode reference=simple.Parent is MemberAccessExpressionSyntax access&&access.Name==simple?access:simple;
                    if(reference.Parent is not InvocationExpressionSyntax invocation||invocation.Expression!=reference)
                        Add("AP001","외부 메서드 그룹은 검사 래퍼를 우회할 수 있어 지원하지 않습니다. 동기 람다 안에서 직접 호출하세요.",simple.GetLocation(),EssentialNamespace(referenced.ContainingType)?"essential":"unsupported");
                }
                if (symbol is IPropertySymbol property && !(foundations && (Own(property) || ExceptionType(property.ContainingType) && property.Name == "Message")) && !(Collection(property.ContainingType) && property.Name is "Count" or "Item") && !(property.ContainingType.SpecialType == SpecialType.System_Array && property.Name == "Length") && !(property.ContainingType.SpecialType == SpecialType.System_String && property.Name == "Length")) Add("AR002", "승인되지 않은 속성입니다.", node.GetLocation());
                if (symbol is IFieldSymbol field && !Own(field) && !(field.IsConst && Scalar(field.ContainingType)) && !ValueShapes.Struct(field.ContainingType) && !ValueShapes.Tuple(field.ContainingType)) Add("AR002", "승인되지 않은 필드입니다.", node.GetLocation());
            }
        }
        foreach (var start in edges.Keys)
        {
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default); var queue = new Queue<ISymbol>(edges[start]);
            while (queue.TryDequeue(out var next))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SymbolEqualityComparer.Default.Equals(start, next)) { Add(foundations ? "AW001" : "AR009", foundations ? "재귀 호출은 깊이·시간 예산 검사를 적용합니다." : "직접/상호 재귀 호출은 금지됩니다.", start.Locations[0], foundations ? "performance" : null, foundations ? "warning" : "error"); break; }
                if (seen.Add(next) && edges.TryGetValue(next, out var children)) foreach (var child in children) queue.Enqueue(child);
            }
        }
        if (profile==CSharpProfiles.Foundations && !HasErrors()) Add("AW002", "내부 검사 후보입니다. 공개 실행 허가는 별도입니다.", root.GetLocation(), "candidate", "warning");
        return Result();
    }
}
