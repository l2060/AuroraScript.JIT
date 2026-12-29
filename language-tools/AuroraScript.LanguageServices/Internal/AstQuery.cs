using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler;
using AuroraScript.LanguageServices.Text;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Internal;

internal static class AstQuery
{
    public static AstQueryContext? Find(AstNode root, TextPosition position)
    {
        var state = new QueryState(position);
        Visit(root, state);
        if (state.Expression == null &&
            state.Parameter == null &&
            state.Call == null &&
            state.TypeReference == null)
        {
            return null;
        }

        return new AstQueryContext
        {
            Expression = state.Expression,
            DestructuredKey = state.DestructuredKey,
            TypeReference = state.TypeReference,
            TypeQualifier = state.TypeQualifier,
            Name = state.Name,
            Parameter = state.Parameter,
            PropertyAccess = state.PropertyAccess,
            Call = state.Call,
            NewExpression = state.NewExpression,
            IsOnPropertyOwner = state.IsOnPropertyOwner,
            IsOnPropertyName = state.IsOnPropertyName,
            IsAfterMemberAccessDot = state.IsAfterMemberAccessDot
        };
    }

    private static void Visit(AstNode? node, QueryState state)
    {
        if (node == null)
        {
            return;
        }

        if (node.Range.IsValid() && !node.Range.Contains(state.Position))
        {
            return;
        }

        switch (node)
        {
            case ModuleDeclaration module:
                VisitModule(module, state);
                return;
            case BlockStatement block:
                VisitBlock(block, state);
                return;
            case FunctionDeclaration function:
                VisitFunction(function, state);
                return;
            case FunctionTypeDeclaration functionType:
                VisitFunctionType(functionType, state);
                return;
            case TypeDeclaration type:
                VisitTypeDeclaration(type, state);
                return;
            case TypeFieldDeclaration field:
                if (field.Method != null) VisitFunctionType(field.Method, state);
                else VisitTypeReference(field.Type, state);
                return;
            case ParameterDeclaration parameter:
                if (parameter.Name?.Range.Contains(state.Position) == true)
                    state.Parameter = parameter;
                VisitTypeReference(parameter.DeclaredType, state);
                Visit(parameter.Initializer, state);
                return;
            case ContextDeclaration context:
                VisitTypeReference(context.DeclaredType, state);
                return;
            case VariableDeclaration variable:
                VisitTypeReference(variable.DeclaredType, state);
                Visit(variable.Pattern, state);
                Visit(variable.Initializer, state);
                return;
            case ExpressionStatement expressionStatement:
                Visit(expressionStatement.Expression, state);
                return;
            case TypedDocumentExpression typedDocument:
                VisitTypeReference(typedDocument.GetScriptType(), state);
                Visit(typedDocument.Value, state);
                return;
            case IsExpression test:
                VisitTypeReference(test.TargetType, state);
                Visit(test.Value, state);
                return;
            case CheckExpression check:
                VisitTypeReference(check.AssertedType, state);
                Visit(check.Value, state);
                return;
            case NameExpression name:
                state.Expression = name;
                state.Name = name;
                return;
            case SetPropertyExpression setter when setter.Value.Range.Contains(state.Position):
                Visit(setter.Value, state);
                return;
            case PropertyAccessExpression property:
                VisitPropertyAccess(property, state);
                return;
            case FunctionCallExpression call:
                VisitFunctionCall(call, state);
                return;
            case NewExpression newExpression:
                state.NewExpression = newExpression;
                Visit(newExpression.Expression, state);
                return;
            case ConditionalExpression choice:
                Visit(choice.Condition, state);
                Visit(choice.WhenTrue, state);
                Visit(choice.WhenFalse, state);
                return;
            case ObjectDestructuringPattern obj:
                foreach (var property in obj.Properties)
                {
                    if (property.Key is { } key && key.Range.Contains(state.Position) &&
                        key.Range.Offset != property.Range.Offset)
                    {
                        state.Expression = obj;
                        state.DestructuredKey = key;
                        return;
                    }
                    Visit(property.Target, state);
                }
                return;
            case DestructuringPattern pattern:
                for (var i = 0; i < pattern.Count; i++) Visit(pattern.TargetAt(i), state);
                return;
            case AssignmentExpression assignment:
                Visit(assignment.Left, state);
                Visit(assignment.Right, state);
                return;
            case CompoundExpression compound:
                Visit(compound.Left, state);
                Visit(compound.Right, state);
                return;
            case BinaryExpression binary:
                Visit(binary.Left, state);
                Visit(binary.Right, state);
                return;
            case IncludedExpression included:
                Visit(included.Left, state);
                Visit(included.Right, state);
                return;
            case InExpression inExpression:
                Visit(inExpression.Left, state);
                Visit(inExpression.Right, state);
                return;
            case PrefixUnaryExpression prefixUnary:
                Visit(prefixUnary.Expression, state);
                return;
            case UnaryExpression unary:
                Visit(unary.Expression, state);
                return;
            case GetElementExpression getElement:
                Visit(getElement.Object, state);
                Visit(getElement.Index, state);
                return;
            case SetElementExpression setElement:
                Visit(setElement.Object, state);
                Visit(setElement.Index, state);
                Visit(setElement.Value, state);
                return;
            case GroupExpression group:
                VisitList(group.Expressions, state);
                return;
            case ArrayLiteralExpression array:
                VisitList(array.Elements, state);
                return;
            case MapExpression map:
                VisitTypeReference(map.ConstructedType, state);
                VisitList(map.Entries, state);
                return;
            case MapKeyValueExpression mapEntry:
                if (mapEntry.Key.Range.Contains(state.Position) &&
                    (mapEntry.Parent is MapExpression { ConstructedType: not null } or MapExpression { Parent: TypedDocumentExpression } ||
                     mapEntry.Value is not NameExpression nameValue || nameValue.Identifier.Range.Offset != mapEntry.Key.Range.Offset))
                {
                    state.Expression = mapEntry;
                    return;
                }
                Visit(mapEntry.Value, state);
                return;
            case TemplateStringExpression template:
                for (var i = 0; i < template.Parts.Count; i++)
                {
                    Visit(template.Parts[i].Expression, state);
                }
                return;
            case LambdaExpression lambda:
                VisitFunction(lambda.Function, state);
                return;
            case ReturnStatement returnStatement:
                Visit(returnStatement.Expression, state);
                return;
            case ThrowStatement throwStatement:
                Visit(throwStatement.Expression, state);
                return;
            case DeleteStatement deleteStatement:
                Visit(deleteStatement.Expression, state);
                return;
            case IfStatement ifStatement:
                Visit(ifStatement.Condition, state);
                Visit(ifStatement.Body, state);
                Visit(ifStatement.Else, state);
                return;
            case SyncStatement sync:
                Visit(sync.Target, state);
                Visit(sync.Timeout, state);
                Visit(sync.Body, state);
                Visit(sync.Failed, state);
                return;
            case SwitchStatement selection:
                Visit(selection.Selector, state);
                foreach (var arm in selection.Arms)
                {
                    VisitList(arm.Labels, state);
                    Visit(arm.Body, state);
                }
                return;
            case WhileStatement whileStatement:
                Visit(whileStatement.Condition, state);
                Visit(whileStatement.Body, state);
                return;
            case ForStatement forStatement:
                Visit(forStatement.Initializer, state);
                Visit(forStatement.Condition, state);
                Visit(forStatement.Incrementor, state);
                Visit(forStatement.Body, state);
                return;
            case ForInStatement forInStatement:
                Visit(forInStatement.Initializer, state);
                Visit(forInStatement.Iterator, state);
                Visit(forInStatement.Body, state);
                return;
            case TryStatement tryStatement:
                Visit(tryStatement.Body, state);
                Visit(tryStatement.CatchBody, state);
                Visit(tryStatement.FinallyBody, state);
                return;
        }
    }

    private static void VisitModule(ModuleDeclaration module, QueryState state)
    {
        for (var i = 0; i < module.Contexts.Count; i++)
        {
            VisitTypeReference(module.Contexts[i].DeclaredType, state);
        }
        VisitList(module.FunctionTypes, state);
        VisitList(module.Types, state);
        VisitList(module.Statements, state);
        VisitList(module.Functions, state);
    }

    private static void VisitBlock(BlockStatement block, QueryState state)
    {
        VisitList(block.Functions, state);
        VisitList(block.Statements, state);
    }

    private static void VisitFunction(FunctionDeclaration function, QueryState state)
    {
        VisitTypeReference(function.ReturnType, state);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            Visit(function.Parameters[i], state);
        }
        Visit(function.Body, state);
    }

    private static void VisitFunctionType(
        FunctionTypeDeclaration function,
        QueryState state)
    {
        VisitTypeReference(function.ReturnType, state);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            Visit(function.Parameters[i], state);
        }
    }

    private static void VisitTypeDeclaration(
        TypeDeclaration declaration,
        QueryState state)
    {
        for (var i = 0; i < declaration.Fields.Count; i++)
        {
            Visit(declaration.Fields[i], state);
        }
    }

    private static void VisitTypeReference(
        TypeReference? reference,
        QueryState state)
    {
        if (reference?.Token.Range.Contains(state.Position) == true)
        {
            state.TypeReference = reference.Token;
            state.TypeQualifier = reference.Qualifier;
        }
        else if (reference?.Qualifier?.Range.Contains(state.Position) == true)
        {
            state.TypeReference = reference.Token;
            state.TypeQualifier = reference.Qualifier;
        }
    }

    private static void VisitPropertyAccess(PropertyAccessExpression node, QueryState state)
    {
        Visit(node.Object, state);
        Visit(node.Property, state);

        var propertyRange = node.Property is NameExpression name
            ? name.Identifier.Range
            : node.Property.Range;
        if (propertyRange.Contains(state.Position))
        {
            BindPropertyAccess(node, state, onPropertyName: true, onPropertyOwner: false);
            return;
        }

        if (node.Object is NameExpression objectName &&
            objectName.Identifier.Range.Contains(state.Position))
        {
            BindPropertyAccess(node, state, onPropertyName: false, onPropertyOwner: true);
            return;
        }

        var positionLine = state.Position.Line + 1;
        var positionColumn = state.Position.Character + 1;
        if (positionLine == node.Object.Range.EndLine &&
            positionColumn >= node.Object.Range.EndColumn)
        {
            BindPropertyAccess(node, state, onPropertyName: false, onPropertyOwner: false);
            state.IsAfterMemberAccessDot = true;
        }
    }

    private static void BindPropertyAccess(
        PropertyAccessExpression node,
        QueryState state,
        bool onPropertyName,
        bool onPropertyOwner)
    {
        state.Expression = node;
        state.PropertyAccess = node;
        state.IsOnPropertyName = onPropertyName;
        state.IsOnPropertyOwner = onPropertyOwner;
    }

    private static void VisitFunctionCall(FunctionCallExpression node, QueryState state)
    {
        state.Call = node;
        Visit(node.Target, state);
        VisitList(node.Arguments, state);
    }

    private static void VisitList<T>(IReadOnlyList<T> nodes, QueryState state) where T : AstNode
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            Visit(nodes[i], state);
        }
    }

    private sealed class QueryState
    {
        public QueryState(TextPosition position)
        {
            Position = position;
        }

        public TextPosition Position { get; }
        public Expression? Expression { get; set; }
        public Token? DestructuredKey { get; set; }
        public Token? TypeReference { get; set; }
        public Token? TypeQualifier { get; set; }
        public NameExpression? Name { get; set; }
        public ParameterDeclaration? Parameter { get; set; }
        public PropertyAccessExpression? PropertyAccess { get; set; }
        public FunctionCallExpression? Call { get; set; }
        public NewExpression? NewExpression { get; set; }
        public bool IsOnPropertyOwner { get; set; }
        public bool IsOnPropertyName { get; set; }
        public bool IsAfterMemberAccessDot { get; set; }
    }
}
