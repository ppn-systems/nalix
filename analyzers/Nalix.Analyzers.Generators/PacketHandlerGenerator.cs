// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

/// <summary>
/// Generates zero-allocation dispatch compilers for packet controllers.
/// </summary>
[Generator]
public sealed partial class PacketHandlerGenerator : IIncrementalGenerator
{
    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ControllerModel> controllers = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KnownNames.PacketHandlerAttributeMetadataName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => GET_CONTROLLER_MODEL(ctx))
            .Where(static m => m.FullyQualifiedName != null);

        IncrementalValueProvider<ImmutableArray<ControllerModel>> collected = controllers.Collect();

        context.RegisterSourceOutput(collected, static (spc, source) => Execute(source, spc));
    }

    private static ControllerModel GET_CONTROLLER_MODEL(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol controller)
        {
            return default;
        }

        if (controller.IsAbstract || controller.TypeKind == TypeKind.Interface || controller.IsGenericType)
        {
            return default;
        }

        string classFullName = controller.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string name = controller.Name;
        bool isStatic = controller.IsStatic;
        // The global namespace displays as "<global namespace>", which is not a declarable name.
        string namespaceName = controller.ContainingNamespace.IsGlobalNamespace ? "" : controller.ContainingNamespace.ToDisplayString();
        string generatedNamespace = SourceGenNamespaces.Get(controller);

        // The [Inject] partial must reopen every type the controller is nested in (outermost first), or it declares
        // an unrelated top-level class of the same name. Each one is reopened with its own kind of declaration,
        // because partial declarations of a struct, record or interface cannot be mixed with `partial class` (CS0261).
        ImmutableArray<string>.Builder containingTypes = ImmutableArray.CreateBuilder<string>();
        for (INamedTypeSymbol? container = controller.ContainingType; container is not null; container = container.ContainingType)
        {
            containingTypes.Insert(0, $"{TypeKeyword(container)} {SerializationMember.AccessName(container)}");
        }

        List<ISymbol> injectedMembers = [.. controller.GetMembers().Where(m => (m is IFieldSymbol || m is IPropertySymbol) && m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == KnownNames.InjectAttributeMetadataName))];
        bool hasInjectedFields = injectedMembers.Count > 0;

        ImmutableArray<string>.Builder injectedAssignments = ImmutableArray.CreateBuilder<string>();
        foreach (ISymbol member in injectedMembers)
        {
            string typeName = member switch
            {
                IFieldSymbol f => f.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                IPropertySymbol p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                _ => ""
            };
            string prefix = member.IsStatic ? "" : "Instance.";
            string target = $"{prefix}{SerializationMember.AccessName(member)}";

            // A member with an initializer (for example `= ObjectPoolManager.Shared`) keeps that value when nothing is
            // registered for its type, instead of being overwritten with null on every InitializeDependencies.
            string fallback = HAS_INITIALIZER(member) ? $" ?? {target}" : "!";
            injectedAssignments.Add($"            {target} = global::Nalix.Framework.Injection.InstanceManager.Instance.GetExistingInstance<{typeName}>(){fallback};");
        }

        ImmutableArray<HandlerMethodModel>.Builder methods = ImmutableArray.CreateBuilder<HandlerMethodModel>();
        ImmutableArray<Diagnostic>.Builder diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (IMethodSymbol method in controller.GetMembers().OfType<IMethodSymbol>())
        {
            if (method.DeclaredAccessibility != Accessibility.Public && method.DeclaredAccessibility != Accessibility.Internal)
            {
                continue;
            }

            // A generic method cannot be bound to an opcode: the generated call has no type argument to pass, so it
            // would not compile. The analyzer (NALIX058) already treats such methods as not generated; skip them too.
            if (method.IsGenericMethod)
            {
                continue;
            }

            AttributeData? opcodeAttr = method.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == KnownNames.PacketOpcodeAttributeMetadataName);

            if (opcodeAttr == null || opcodeAttr.ConstructorArguments.Length == 0)
            {
                continue;
            }

            object? val = opcodeAttr.ConstructorArguments[0].Value;
            if (val == null)
            {
                continue;
            }

            ushort opcodeVal = Convert.ToUInt16(val);

            if (method.Parameters.Length == 0)
            {
                continue;
            }

            IParameterSymbol firstParam = method.Parameters[0];
            INamedTypeSymbol? packetType = null;
            bool isGenericContext = false;

            if (firstParam.Type is INamedTypeSymbol namedParam && namedParam.IsGenericType && namedParam.TypeArguments.Length == 1)
            {
                string originalDef = namedParam.OriginalDefinition.ToDisplayString();
                if (originalDef is "Nalix.Abstractions.Networking.Packets.IPacketContext<TPacket>"
                    or "Nalix.Runtime.Dispatching.PacketContext<TPacket>")
                {
                    packetType = namedParam.TypeArguments[0] as INamedTypeSymbol;
                    isGenericContext = true;
                }
                else
                {
                    continue;
                }
            }
            else
            {
                continue;
            }

            bool allScopeParamsValid = true;
            ImmutableArray<ScopeParameterModel>.Builder scopeParams = ImmutableArray.CreateBuilder<ScopeParameterModel>();
            for (int i = 1; i < method.Parameters.Length; i++)
            {
                IParameterSymbol sp = method.Parameters[i];
                bool hasFromScope = sp.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == KnownNames.FromScopeAttributeMetadataName
                    || a.AttributeClass?.Name is "FromScope" or "FromScopeAttribute");

                // Trailing parameters MUST have [FromScope] AND must be reference types (class constraint)
                if (!hasFromScope || !sp.Type.IsReferenceType)
                {
                    allScopeParamsValid = false;
                    diagnostics.Add(Diagnostic.Create(
                        GeneratorDiagnosticDescriptors.InvalidScopeParameter,
                        method.Locations.FirstOrDefault() ?? Location.None,
                        method.Name, sp.Name, controller.Name));
                    break;
                }

                string spTypeStr = sp.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                bool isNullable = sp.NullableAnnotation == NullableAnnotation.Annotated;

                scopeParams.Add(new ScopeParameterModel(sp.Name, spTypeStr, isNullable, hasFromScope));
            }

            if (!allScopeParamsValid)
            {
                continue;
            }

            string? pTypeStr = packetType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string expectedPacketTypeStr = packetType != null
                ? $"typeof({pTypeStr})"
                : "null";

            string returnTypeStr = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            bool returnsVoid = method.ReturnsVoid || returnTypeStr == "void";
            bool returnsTaskOrValueTask = false;

            HandlerReturnKind returnKind;
            if (returnsVoid)
            {
                returnKind = HandlerReturnKind.Void;
            }
            else if (method.ReturnType is INamedTypeSymbol nts &&
                     (nts.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks" ||
                      nts.ToDisplayString().StartsWith("global::System.Threading.Tasks.") ||
                      nts.ToDisplayString().StartsWith("System.Threading.Tasks.")))
            {
                if (nts.Name == "ValueTask")
                {
                    returnKind = nts.IsGenericType ? HandlerReturnKind.GenericValueTask : HandlerReturnKind.NonGenericValueTask;
                    if (!nts.IsGenericType)
                    {
                        returnsTaskOrValueTask = true;
                    }
                }
                else if (nts.Name == "Task")
                {
                    returnKind = nts.IsGenericType ? HandlerReturnKind.GenericTask : HandlerReturnKind.NonGenericTask;
                    if (!nts.IsGenericType)
                    {
                        returnsTaskOrValueTask = true;
                    }
                }
                else
                {
                    returnKind = HandlerReturnKind.SyncValue;
                }
            }
            else if (method.ReturnType is INamedTypeSymbol namedEnumerable &&
                     namedEnumerable.IsGenericType &&
                     namedEnumerable.Name == "IAsyncEnumerable")
            {
                returnKind = HandlerReturnKind.AsyncEnumerable;
            }
            else
            {
                returnKind = HandlerReturnKind.SyncValue;
            }

            // #391: a handler that returns IAsyncEnumerable<T> runs its body lazily — nothing in it
            // executes until the first MoveNextAsync — so a bridge (concrete-typed) context must stay
            // rented until the whole stream is consumed or disposed, not just until this method call
            // returns the (not-yet-started) enumerable object. See PacketContextBridge.WrapStream.
            bool returnsAsyncEnumerable = returnKind == HandlerReturnKind.AsyncEnumerable;

            string metadataExpr = EmitMetadataExpression(method, opcodeVal);

            methods.Add(new HandlerMethodModel(
                methodName: method.Name,
                isStatic: method.IsStatic,
                opcodeVal: opcodeVal,
                returnTypeStr: returnTypeStr,
                expectedPacketTypeStr: expectedPacketTypeStr,
                isGenericContext: isGenericContext,
                packetTypeStr: pTypeStr,
                metadataExpr: metadataExpr,
                returnsTaskOrValueTask: returnsTaskOrValueTask,
                returnsVoid: returnsVoid,
                returnsAsyncEnumerable: returnsAsyncEnumerable,
                returnKind: returnKind,
                scopeParameters: scopeParams.ToImmutable()
            ));
        }

        return new ControllerModel(
            classFullName, name, TypeKeyword(controller), isStatic, namespaceName, generatedNamespace, containingTypes.ToImmutable(),
            hasInjectedFields, injectedAssignments.ToImmutable(), methods.ToImmutable(),
            diagnostics.ToImmutable());
    }

    /// <summary>
    /// Returns the keyword(s) that reopen <paramref name="type"/> as a partial declaration.
    /// </summary>
    private static string TypeKeyword(INamedTypeSymbol type) => type switch
    {
        { TypeKind: TypeKind.Interface } => "interface",
        { IsRecord: true, IsValueType: true } => "record struct",
        { IsRecord: true } => "record",
        { IsValueType: true } => "struct",
        _ => "class"
    };

    private static void Execute(ImmutableArray<ControllerModel> targets, SourceProductionContext context)
    {
        HashSet<string> seen = new();

        List<ControllerModel> distinctControllers = [.. targets
            .Where(static p => p.FullyQualifiedName != null)
            .Where(p => seen.Add(p.FullyQualifiedName))
            .OrderBy(static p => p.FullyQualifiedName)];

        foreach (ControllerModel controller in distinctControllers)
        {
            if (controller.Diagnostics.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (Diagnostic diagnostic in controller.Diagnostics)
            {
                context.ReportDiagnostic(diagnostic);
            }
        }

        if (distinctControllers.Count == 0)
        {
            return;
        }

        string generatedNamespace = distinctControllers[0].GeneratedNamespace;

        StringBuilder sb = new();
        _ = sb.AppendLine("// <auto-generated/>");
        _ = sb.AppendLine("// Copyright (c) 2026 PPN Corporation. All rights reserved.");
        _ = sb.AppendLine("// Licensed under the Apache License, Version 2.0.");
        _ = sb.AppendLine();
        _ = sb.AppendLine("#pragma warning disable CS1591");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        _ = sb.AppendLine("using System;");
        _ = sb.AppendLine("using System.Threading.Tasks;");
        _ = sb.AppendLine("using System.Runtime.CompilerServices;");
        _ = sb.AppendLine("using Nalix.Runtime.Dispatching;");
        _ = sb.AppendLine("using Nalix.Abstractions.Networking.Packets;");
        _ = sb.AppendLine();

        _ = sb.AppendLine($"namespace {generatedNamespace}.Handlers");
        _ = sb.AppendLine("{");
        _ = sb.AppendLine();

        Dictionary<string, string> compilerNames = new();
        foreach (IGrouping<string, ControllerModel>? group in distinctControllers.GroupBy(c => c.Name))
        {
            bool isCollision = group.Count() > 1;
            foreach (ControllerModel controller in group)
            {
                string suffix = isCollision ? $"_{GetDeterministicHash(controller.FullyQualifiedName)}" : "";
                compilerNames[controller.FullyQualifiedName] = $"__Compiler_{controller.Name}{suffix}";
            }
        }

        foreach (ControllerModel controller in distinctControllers)
        {
            EMIT_COMPILER(sb, controller, compilerNames[controller.FullyQualifiedName]);
            EMIT_PARTIAL_CLASS(context, controller);
        }

        _ = sb.AppendLine("}"); // End generatedNamespace
        _ = sb.AppendLine();
        _ = sb.AppendLine($"namespace {generatedNamespace}");
        _ = sb.AppendLine("{");
        _ = sb.AppendLine($"    internal static class PacketHandlerGenerated");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        [ModuleInitializer]");
        _ = sb.AppendLine("        internal static void Initialize()");
        _ = sb.AppendLine("        {");

        foreach (ControllerModel controller in distinctControllers)
        {
            string compilerName = compilerNames[controller.FullyQualifiedName];
            _ = sb.AppendLine($"            global::Nalix.Runtime.Dispatching.PacketHandlerRegistry.Register(typeof({controller.FullyQualifiedName}), new global::{generatedNamespace}.Handlers.{compilerName}());");
        }

        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");

        context.AddSource($"PacketHandlerGenerated.cs", sb.ToString());
    }

    private static bool HAS_INITIALIZER(ISymbol member)
    {
        foreach (SyntaxReference reference in member.DeclaringSyntaxReferences)
        {
            switch (reference.GetSyntax())
            {
                case VariableDeclaratorSyntax { Initializer: not null }:
                case PropertyDeclarationSyntax { Initializer: not null }:
                    return true;
                default:
                    break;
            }
        }

        return false;
    }
}
