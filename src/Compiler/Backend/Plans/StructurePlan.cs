using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend.Code;
using System.Collections.Generic;
using System.Threading;

namespace AuroraScript.Compiler.Backend.Plans
{
    // Field order is the storage layout. Writable fields are invariant, including
    // nested declarations. Matching therefore never recurses into an object graph.
    internal sealed class StructurePlan
    {
        public TypeDeclaration Type { get; }
        public int Index { get; }
        public string Identity { get; }
        public string[] Contracts { get; }
        private readonly Dictionary<string, int> _slots;
        private Dictionary<StructurePlan, bool> _compatibility;

        private StructurePlan(TypeDeclaration type, int index)
        {
            Type = type;
            Index = index;
            Identity = type.Range.FileName + "#" + type.Name.Value;
            Contracts = new string[type.Fields.Count];
            _slots = new(type.Fields.Count, System.StringComparer.Ordinal);
            for (int i = 0; i < type.Fields.Count; i++)
            {
                var field = type.Fields[i];
                _slots.Add(field.Name.Value, i);
                var reference = field.Type;
                Contracts[i] = reference.Declaration switch
                {
                    FunctionTypeDeclaration fn => "func:" + fn.Signature.Arity + ":" +
                        TypeReferenceFacts.SignatureTypes(fn.Signature, out _),
                    TypeDeclaration child => "type:" + child.Range.FileName + "#" + child.Name.Value,
                    _ => reference.DisplayName
                };
            }
        }

        internal int Slot(string name) => _slots.GetValueOrDefault(name, -1);

        internal bool Accepts(StructurePlan source)
        {
            if (this == source) return true;
            if (source.Contracts.Length < Contracts.Length) return false;
            if (_compatibility != null && _compatibility.TryGetValue(source, out var result)) return result;
            result = true;
            for (int i = 0; i < Contracts.Length; i++)
            {
                var slot = source.Slot(Type.Fields[i].Name.Value);
                if (slot >= 0 && Contracts[i] == source.Contracts[slot]) continue;
                result = false;
                break;
            }
            (_compatibility ??= new())[source] = result;
            return result;
        }

        internal static Dictionary<TypeDeclaration, StructurePlan> Link(ModulePlan[] modules, CancellationToken token)
        {
            Dictionary<TypeDeclaration, StructurePlan> plans = null;
            foreach (var module in modules)
            foreach (var declaration in module.Declaration.Types)
            {
                token.ThrowIfCancellationRequested();
                plans ??= new(ReferenceEqualityComparer.Instance);
                plans.Add(declaration, new(declaration, plans.Count));
            }
            return plans;
        }
    }
}
