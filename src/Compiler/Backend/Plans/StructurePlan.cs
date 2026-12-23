using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend.Code;
using System.Collections.Generic;
using System.Text;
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
                if (reference == null) continue;
                Contracts[i] = reference.Declaration switch
                {
                    FunctionTypeDeclaration fn => "func:" + fn.Signature.Arity + ":" +
                        TypeReferenceFacts.SignatureTypes(fn.Signature, out _),
                    TypeDeclaration child => "type:" + child.Range.FileName + "#" + child.Name.Value,
                    _ => reference.DisplayName
                };
            }
            if (type.IsAnonymous)
            {
                // Private layouts may change independently on hot reload. Length
                // prefixes also disambiguate arbitrary quoted property names.
                var key = new StringBuilder(Identity);
                for (int i = 0; i < Contracts.Length; i++)
                {
                    var name = type.Fields[i].Name.Value;
                    key.Append('|').Append(name.Length).Append(':').Append(name)
                        .Append(Contracts[i]?.Length ?? 0).Append(':').Append(Contracts[i]);
                }
                Identity = key.ToString();
            }
        }

        internal int Slot(string name) => _slots.GetValueOrDefault(name, -1);

        internal bool Accepts(StructurePlan source)
        {
            if (this == source) return true;
            if (source.Type.IsAnonymous || Type.IsAnonymous) return false;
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
            // Named slots keep their original indices regardless of local TDoc literals.
            foreach (var module in modules)
            {
                if (module.Declaration.AnonymousTypes == null) continue;
                foreach (var declaration in module.Declaration.AnonymousTypes)
                {
                    plans ??= new(ReferenceEqualityComparer.Instance);
                    plans.Add(declaration, new(declaration, plans.Count));
                }
            }
            return plans;
        }
    }
}
