using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace CSharpMcp;

/// <summary>
/// 使用 Roslyn 解析 C# 源文件，提取大纲信息
/// </summary>
public static class CSharpOutlineParser
{
    public static string ParseFile(string filePath)
    {
        var code = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseCode(code, filePath);
    }

    public static string ParseCode(string code, string filePath = "")
    {
        var tree = CSharpSyntaxTree.ParseText(code);
        var root = tree.GetCompilationUnitRoot();
        var sb = new StringBuilder();

        if (!string.IsNullOrEmpty(filePath))
            sb.AppendLine($"文件: {filePath}");

        // usings
        var usings = root.Usings;
        if (usings.Count > 0)
            sb.AppendLine($"引用: {usings.Count} 个 using");

        // 处理顶层成员（namespace 或直接的类型声明）
        foreach (var member in root.Members)
        {
            ProcessMember(member, sb, 0);
        }

        return sb.ToString().TrimEnd();
    }

    static void ProcessMember(MemberDeclarationSyntax member, StringBuilder sb, int indent)
    {
        var prefix = new string(' ', indent * 2);

        switch (member)
        {
            case NamespaceDeclarationSyntax ns:
                sb.AppendLine($"{prefix}命名空间: {ns.Name}");
                foreach (var m in ns.Members) ProcessMember(m, sb, indent);
                break;

            case FileScopedNamespaceDeclarationSyntax ns:
                sb.AppendLine($"{prefix}命名空间: {ns.Name}");
                foreach (var m in ns.Members) ProcessMember(m, sb, indent);
                break;

            case ClassDeclarationSyntax cls:
                ProcessTypeDeclaration(cls, "class", sb, indent);
                break;

            case InterfaceDeclarationSyntax iface:
                ProcessTypeDeclaration(iface, "interface", sb, indent);
                break;

            case StructDeclarationSyntax str:
                ProcessTypeDeclaration(str, "struct", sb, indent);
                break;

            case RecordDeclarationSyntax rec:
                var recKind = rec.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record";
                ProcessTypeDeclaration(rec, recKind, sb, indent);
                break;

            case EnumDeclarationSyntax enumDecl:
                ProcessEnum(enumDecl, sb, indent);
                break;

            case DelegateDeclarationSyntax del:
                sb.AppendLine($"{prefix}{GetModifiers(del.Modifiers)}delegate {del.ReturnType} {del.Identifier}{del.TypeParameterList}({FormatParams(del.ParameterList)})  ({LineSpan(del)})");
                break;
        }
    }

    static void ProcessTypeDeclaration(TypeDeclarationSyntax type, string kind, StringBuilder sb, int indent)
    {
        var prefix = new string(' ', indent * 2);
        var line = GetLineNumber(type);
        var endLine = GetEndLineNumber(type);
        var mods = GetModifiers(type.Modifiers);
        var name = type.Identifier.Text;
        var typeParams = type.TypeParameterList?.ToString() ?? "";
        var baseList = type.BaseList != null ? $" : {type.BaseList.Types}" : "";

        sb.AppendLine();
        sb.AppendLine($"{prefix}{mods}{kind} {name}{typeParams}{baseList}  (行 {line}-{endLine})");

        // 分类收集成员
        var fields = new List<string>();
        var properties = new List<string>();
        var events = new List<string>();
        var constructors = new List<string>();
        var methods = new List<string>();
        var nestedTypes = new List<MemberDeclarationSyntax>();

        foreach (var member in type.Members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax field:
                    foreach (var v in field.Declaration.Variables)
                    {
                        fields.Add($"{prefix}  {GetModifiers(field.Modifiers)}{field.Declaration.Type} {v.Identifier}  ({LineSpan(field)})");
                    }
                    break;

                case PropertyDeclarationSyntax prop:
                    var accessors = GetPropertyAccessors(prop);
                    properties.Add($"{prefix}  {GetModifiers(prop.Modifiers)}{prop.Type} {prop.Identifier} {{ {accessors} }}  ({LineSpan(prop)})");
                    break;

                case IndexerDeclarationSyntax indexer:
                    properties.Add($"{prefix}  {GetModifiers(indexer.Modifiers)}{indexer.Type} this[{FormatParams(indexer.ParameterList)}]  ({LineSpan(indexer)})");
                    break;

                case EventDeclarationSyntax evt:
                    events.Add($"{prefix}  {GetModifiers(evt.Modifiers)}event {evt.Type} {evt.Identifier}  ({LineSpan(evt)})");
                    break;

                case EventFieldDeclarationSyntax evtField:
                    foreach (var v in evtField.Declaration.Variables)
                    {
                        events.Add($"{prefix}  {GetModifiers(evtField.Modifiers)}event {evtField.Declaration.Type} {v.Identifier}  ({LineSpan(evtField)})");
                    }
                    break;

                case ConstructorDeclarationSyntax ctor:
                    var ctorInit = ctor.Initializer != null ? $" : {ctor.Initializer.ThisOrBaseKeyword}(...)" : "";
                    constructors.Add($"{prefix}  {GetModifiers(ctor.Modifiers)}{ctor.Identifier}({FormatParams(ctor.ParameterList)}){ctorInit}  ({LineSpan(ctor)})");
                    break;

                case DestructorDeclarationSyntax dtor:
                    methods.Add($"{prefix}  ~{dtor.Identifier}()  ({LineSpan(dtor)})");
                    break;

                case MethodDeclarationSyntax method:
                    var mTypeParams = method.TypeParameterList?.ToString() ?? "";
                    methods.Add($"{prefix}  {GetModifiers(method.Modifiers)}{method.ReturnType} {method.Identifier}{mTypeParams}({FormatParams(method.ParameterList)})  ({LineSpan(method)})");
                    break;

                case OperatorDeclarationSyntax op:
                    methods.Add($"{prefix}  {GetModifiers(op.Modifiers)}{op.ReturnType} operator {op.OperatorToken}({FormatParams(op.ParameterList)})  ({LineSpan(op)})");
                    break;

                case ConversionOperatorDeclarationSyntax conv:
                    methods.Add($"{prefix}  {GetModifiers(conv.Modifiers)}{conv.ImplicitOrExplicitKeyword} operator {conv.Type}({FormatParams(conv.ParameterList)})  ({LineSpan(conv)})");
                    break;

                case TypeDeclarationSyntax _:
                case EnumDeclarationSyntax _:
                case DelegateDeclarationSyntax _:
                    nestedTypes.Add(member);
                    break;
            }
        }

        // 输出各分类
        if (fields.Count > 0)
        {
            sb.AppendLine($"{prefix}  // 字段");
            fields.ForEach(f => sb.AppendLine(f));
        }
        if (properties.Count > 0)
        {
            sb.AppendLine($"{prefix}  // 属性");
            properties.ForEach(p => sb.AppendLine(p));
        }
        if (events.Count > 0)
        {
            sb.AppendLine($"{prefix}  // 事件");
            events.ForEach(e => sb.AppendLine(e));
        }
        if (constructors.Count > 0)
        {
            sb.AppendLine($"{prefix}  // 构造函数");
            constructors.ForEach(c => sb.AppendLine(c));
        }
        if (methods.Count > 0)
        {
            sb.AppendLine($"{prefix}  // 方法");
            methods.ForEach(m => sb.AppendLine(m));
        }
        if (nestedTypes.Count > 0)
        {
            sb.AppendLine($"{prefix}  // 嵌套类型");
            foreach (var nt in nestedTypes) ProcessMember(nt, sb, indent + 1);
        }
    }

    static void ProcessEnum(EnumDeclarationSyntax enumDecl, StringBuilder sb, int indent)
    {
        var prefix = new string(' ', indent * 2);
        var mods = GetModifiers(enumDecl.Modifiers);
        var baseList = enumDecl.BaseList != null ? $" : {enumDecl.BaseList.Types}" : "";

        sb.AppendLine();
        sb.AppendLine($"{prefix}{mods}enum {enumDecl.Identifier}{baseList}  ({LineSpan(enumDecl)})");
        foreach (var member in enumDecl.Members)
        {
            var value = member.EqualsValue != null ? $" {member.EqualsValue}" : "";
            sb.AppendLine($"{prefix}  {member.Identifier}{value}  ({LineSpan(member)})");
        }
    }

    static string GetModifiers(SyntaxTokenList modifiers)
    {
        if (modifiers.Count == 0) return "";
        return string.Join(" ", modifiers.Select(m => m.Text)) + " ";
    }

    static string FormatParams(BaseParameterListSyntax? paramList)
    {
        if (paramList == null || paramList.Parameters.Count == 0) return "";
        return string.Join(", ", paramList.Parameters.Select(p =>
        {
            var parts = new List<string>();
            if (p.Modifiers.Count > 0)
                parts.Add(string.Join(" ", p.Modifiers.Select(m => m.Text)));
            if (p.Type != null)
                parts.Add(p.Type.ToString());
            if (p.Identifier != default)
                parts.Add(p.Identifier.Text);
            if (p.Default != null)
                parts.Add(p.Default.ToString());
            return string.Join(" ", parts);
        }));
    }

    static string GetPropertyAccessors(PropertyDeclarationSyntax prop)
    {
        if (prop.AccessorList == null)
        {
            return prop.ExpressionBody != null ? "get;" : "";
        }
        return string.Join(" ", prop.AccessorList.Accessors.Select(a =>
        {
            var mods = a.Modifiers.Count > 0 ? string.Join(" ", a.Modifiers.Select(m => m.Text)) + " " : "";
            return $"{mods}{a.Keyword};";
        }));
    }

    static int GetLineNumber(SyntaxNode node)
    {
        return node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }

    static int GetEndLineNumber(SyntaxNode node)
    {
        return node.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
    }

    static string LineSpan(SyntaxNode node)
    {
        var start = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var end = node.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
        return start == end ? $"行 {start}" : $"行 {start}-{end}";
    }
}
