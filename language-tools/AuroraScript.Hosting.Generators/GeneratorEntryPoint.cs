using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AuroraScript.Hosting.Generators
{
    [Generator]
    public sealed partial class AuroraExportGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var nativeTypes = context.SyntaxProvider.ForAttributeWithMetadataName(
                NativeTypeAttribute,
                static (node, _) => node is TypeDeclarationSyntax,
                static (context, cancellationToken) => ParseNativeObject(context, cancellationToken));
            var allNativeTypes = nativeTypes.Collect();

            context.RegisterSourceOutput(
                allNativeTypes,
                static (productionContext, models) => ExecuteNativeObjects(productionContext, models));
            context.RegisterSourceOutput(
                allNativeTypes,
                static (productionContext, models) =>
                    EmitNativeObjectCatalog(productionContext, models));
        }
    }
}
