using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend.Code;
using System.Collections.Generic;
using System.Threading;

namespace AuroraScript.Compiler.Backend.Plans
{
    // A connected set of declarations shares one check method. Index identifies
    // the declaration within that method, independently of names and aliases.
    internal sealed class StructurePlan(TypeDeclaration type)
    {
        public TypeDeclaration Type { get; } = type;
        public StructurePlan[] Children { get; private set; }
        public List<StructurePlan> Group { get; private set; }
        public int Index { get; private set; }
        public bool TrackIdentity { get; private set; } = true;
        private List<StructurePlan> _parents;

        internal static Dictionary<TypeDeclaration, StructurePlan> Link(ModulePlan[] modules, CancellationToken token)
        {
            if (!System.Array.Exists(modules, static m => m.Declaration.Types.Count != 0)) return null;
            var plans = new Dictionary<TypeDeclaration, StructurePlan>(ReferenceEqualityComparer.Instance);
            var pending = new List<StructurePlan>();
            foreach (var module in modules)
            {
                var declarations = module.Declaration.Types;
                for (var i = 0; i < declarations.Count; i++) Add(declarations[i]);
            }

            // Resolve each field in the declaring module, including imported shapes.
            for (var i = 0; i < pending.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var plan = pending[i];
                var fields = plan.Type.Fields;
                for (var j = 0; j < fields.Count; j++)
                {
                    if (!TypeReferenceFacts.TryGetCustomType(plan.Type.Parent as ModuleDeclaration,
                        fields[j].Type, out var nested)) continue;
                    var child = Add(nested);
                    (plan.Children ??= new StructurePlan[fields.Count])[j] = child;
                    (child._parents ??= new()).Add(plan);
                }
            }

            pending.Clear();
            foreach (var plan in plans.Values)
            {
                if (plan._parents == null) pending.Add(plan);
                if (plan.Group == null && (plan.Children != null || plan._parents != null))
                    plan.BuildGroup();
            }

            // A unique path from a root cannot revisit an object under the same
            // declaration. Cycles, joins and their descendants retain tracking.
            for (var i = 0; i < pending.Count; i++)
            {
                var plan = pending[i];
                plan.TrackIdentity = false;
                if (plan.Children == null) continue;
                foreach (var child in plan.Children)
                    if (child?._parents.Count == 1) pending.Add(child);
            }
            foreach (var plan in plans.Values) plan._parents = null;
            return plans;

            StructurePlan Add(TypeDeclaration declaration)
            {
                if (!plans.TryGetValue(declaration, out var plan))
                {
                    plans.Add(declaration, plan = new(declaration));
                    pending.Add(plan);
                }
                return plan;
            }
        }

        private void BuildGroup()
        {
            var group = new List<StructurePlan>();
            Include(this);
            for (var i = 0; i < group.Count; i++)
            {
                var plan = group[i];
                if (plan.Children != null)
                    foreach (var child in plan.Children) Include(child);
                if (plan._parents != null)
                    foreach (var parent in plan._parents) Include(parent);
            }

            void Include(StructurePlan plan)
            {
                if (plan == null || plan.Group != null) return;
                plan.Group = group;
                plan.Index = group.Count;
                group.Add(plan);
            }
        }
    }
}
