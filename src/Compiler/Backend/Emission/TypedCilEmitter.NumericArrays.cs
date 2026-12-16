using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        // Only unobservable, append-only arrays reach this representation.
        // List<T> owns growth and bounds checks. No backing reference survives a push.
        private sealed class NumericList(Type storage, StackValueKind kind)
        {
            private static readonly NumericList Integers = new(typeof(List<int>), StackValueKind.Int32);
            private static readonly NumericList Numbers = new(typeof(List<double>), StackValueKind.Number);
            public static NumericList For(FlowValueType type) => type == FlowValueType.Int32 ? Integers : Numbers;

            public readonly MethodInfo AsSpan = typeof(CollectionsMarshal).GetMethod(nameof(CollectionsMarshal.AsSpan))
                .MakeGenericMethod(storage.GenericTypeArguments);
            public readonly MethodInfo SpanLength = typeof(Span<>).MakeGenericType(storage.GenericTypeArguments).GetProperty("Length").GetMethod;
            public readonly MethodInfo SpanItem = typeof(Span<>).MakeGenericType(storage.GenericTypeArguments).GetProperty("Item").GetMethod;
            public readonly Type Storage = storage;
            public readonly StackValueKind ItemKind = kind;
            public readonly ConstructorInfo Constructor = storage.GetConstructor([typeof(int)]);
            public readonly MethodInfo Count = storage.GetProperty(nameof(List<int>.Count)).GetMethod;
            public readonly MethodInfo Add = storage.GetMethod(nameof(List<int>.Add));
            public readonly MethodInfo Item = storage.GetProperty("Item").GetMethod;
        }

        private void EmitNumericList(LocalSlotId slot, Expression source, NumericList list)
        {
            if (source is FunctionCallExpression factory)
            {
                _code.TryGetHostCall(factory, out var target);
                var type = target.GetScriptParameterType(0);
                EmitHostExportArgument(factory.Arguments[0], target.ParameterKinds[0], type);
                if (type == typeof(int))
                {
                    _il.Emit(OpCodes.Conv_I8);
                    type = typeof(long);
                }
                _il.Emit(OpCodes.Call, typeof(ScriptArray).GetMethod(nameof(ScriptArray.NormalizeCapacity), [type]));
            }
            else EmitInt32(((ArrayLiteralExpression)source).Elements.Count);
            _il.Emit(OpCodes.Newobj, list.Constructor);
            if (source is ArrayLiteralExpression literal)
            {
                for (var i = 0; i < literal.Elements.Count; i++)
                {
                    _il.Emit(OpCodes.Dup);
                    EmitNumericAppend(list, literal.Elements[i]);
                }
            }
            _il.Emit(OpCodes.Stloc, _locals[slot.Value]);
        }

        private void EmitNumericAppend(NumericList list, Expression value)
        {
            if (list.ItemKind == StackValueKind.Int32) EmitInt32Value(value);
            else EmitNumber(value);
            _il.Emit(OpCodes.Callvirt, list.Add);
        }

        private bool TryLoadNumericList(Expression receiver, out NumericList list, out bool view)
        {
            list = null;
            view = false;
            if (_code.NumericArrays == null || receiver is not NameExpression name) return false;
            var binding = _code.GetName(name);
            if (!binding.IsLocal || !_code.NumericArrays.TryGetValue(binding.Local.Value, out var type)) return false;
            list = NumericList.For(type);
            view = _listView.Span != null && _listView.Slot == binding.Local.Value;
            if (view) _il.Emit(OpCodes.Ldloca, _listView.Span);
            else _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
            return true;
        }

        private (int Slot, LocalBuilder Span) _listView;

        // A span may only be kept across iterations when no path (including
        // nested loops, finally and the incrementor) can append to this list.
        private void BeginListView(Statement loop, Expression condition)
        {
            if (_code.NumericArrays == null ||
                condition is not BinaryExpression { Left: NameExpression, Right: GetPropertyExpression { Object: NameExpression name } } ||
                _code.GetName(name) is not { IsLocal: true } binding ||
                !_code.NumericArrays.TryGetValue(binding.Local.Value, out var element)) return;
            var writes = new AppendVisitor(_code, binding.Local.Value);
            writes.Visit(loop);
            if (writes.Found) return;
            var list = NumericList.For(element);
            var span = DeclareLocal(list.AsSpan.ReturnType);
            _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
            _il.Emit(OpCodes.Call, list.AsSpan);
            _il.Emit(OpCodes.Stloc, span);
            _listView = (binding.Local.Value, span);
        }

        private struct AppendVisitor(TypedFunctionCode code, int slot) : IAstChildVisitor
        {
            public bool Found { get; private set; }
            public void Visit(AstNode node)
            {
                if (Found || node is FunctionDeclaration or LambdaExpression) return;
                if (node is FunctionCallExpression { Target: GetPropertyExpression { Object: NameExpression name } } &&
                    code.GetName(name) is { IsLocal: true } binding && binding.Local.Value == slot)
                {
                    Found = true;
                    return;
                }
                AstTraversal.VisitChildren(node, ref this);
            }
        }
    }
}
