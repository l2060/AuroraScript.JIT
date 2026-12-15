using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;

namespace AuroraScript.Compiler.Backend.Emission
{
    // Observations are compile-time only. A site is a selected code path, not a runtime counter.
    internal interface IEmissionObserver
    {
        void Function(ModulePlan module, FunctionPlan function, TypedFunctionCode code, bool direct);
        void Site(FunctionPlan function, EmissionSite kind, AstNode node, string symbol = null);
    }

    internal enum EmissionSite
    {
        DirectCall, ValueCall, DynamicPropertyRead, DeclaredFieldRead, ModuleRead,
        PackedRead, PackedWrite, NumericArithmetic, DynamicBinary, ObjectConstruction,
        ArrayConstruction, ClosureConstruction, ProvenAssertion
    }
}
