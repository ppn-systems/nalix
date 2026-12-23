// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

[Generator]
public sealed class RpcClientGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat s_fullyQualifiedNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public enum RpcParameterKind : byte
    {
        Packet = 0,
        Encrypt = 1,
        CancellationToken = 2,
        RequestOptions = 3,
        Predicate = 4,
        Other = 5
    }

    public readonly struct RpcParameterModel : IEquatable<RpcParameterModel>
    {
        public string Type { get; }
        public string Name { get; }
        public string DefaultValue { get; }
        public RpcParameterKind Kind { get; }

        public RpcParameterModel(string type, string name, string defaultValue, RpcParameterKind kind)
        {
            this.Type = type;
            this.Name = name;
            this.DefaultValue = defaultValue;
            this.Kind = kind;
        }

        public bool Equals(RpcParameterModel other) => this.Type == other.Type && this.Name == other.Name && this.DefaultValue == other.DefaultValue && this.Kind == other.Kind;
        public override bool Equals(object obj) => obj is RpcParameterModel other && this.Equals(other);
        public override int GetHashCode() => (this.Type, this.Name, this.DefaultValue, this.Kind).GetHashCode();
    }

    public readonly struct RpcMethodModel : IEquatable<RpcMethodModel>
    {
        public string Name { get; }
        public string ReturnType { get; }
        public string GenericArgument { get; }
        public ImmutableArray<RpcParameterModel> Parameters { get; }

        /// <summary>
        /// For a generic method, the fully qualified interface that declares it; empty otherwise. A generic method is
        /// implemented explicitly, so it inherits the interface method's type parameter constraints.
        /// </summary>
        public string ExplicitInterface { get; }

        /// <summary>The method's type parameter list, such as <c>&lt;TResponse&gt;</c>; empty for a non-generic method.</summary>
        public string TypeParameters { get; }

        /// <summary>The <c>class</c> or <c>default</c> constraint clauses an explicit implementation must restate.</summary>
        public string ConstraintClauses { get; }

        public RpcMethodModel(string name, string returnType, string genericArgument, ImmutableArray<RpcParameterModel> parameters,
            string explicitInterface = "", string typeParameters = "", string constraintClauses = "")
        {
            this.Name = name;
            this.ReturnType = returnType;
            this.GenericArgument = genericArgument;
            this.Parameters = parameters;
            this.ExplicitInterface = explicitInterface;
            this.TypeParameters = typeParameters;
            this.ConstraintClauses = constraintClauses;
        }

        public bool Equals(RpcMethodModel other)
        {
            if (this.Name != other.Name || this.ReturnType != other.ReturnType || this.GenericArgument != other.GenericArgument ||
                this.ExplicitInterface != other.ExplicitInterface || this.TypeParameters != other.TypeParameters ||
                this.ConstraintClauses != other.ConstraintClauses)
            {
                return false;
            }

            return Internal.ModelEquality.SequenceEqual(this.Parameters, other.Parameters);
        }
        public override bool Equals(object obj) => obj is RpcMethodModel other && this.Equals(other);
        public override int GetHashCode()
        {
            int hash = (this.Name, this.ReturnType, this.GenericArgument, this.ExplicitInterface, this.TypeParameters, this.ConstraintClauses).GetHashCode();
            if (!this.Parameters.IsDefaultOrEmpty)
            {
                foreach (RpcParameterModel p in this.Parameters)
                {
                    hash = (hash * 397) ^ p.GetHashCode();
                }
            }

            return hash;
        }
    }

    public readonly struct RpcServiceModel : IEquatable<RpcServiceModel>
    {
        public string InterfaceName { get; }

        /// <summary>
        /// The fully qualified interface type, so a service nested in another type is still found
        /// from the generated client, which is emitted directly in the namespace.
        /// </summary>
        public string InterfaceTypeName { get; }
        public string NamespaceName { get; }

        /// <summary>
        /// The names of the types the interface is nested in, outermost first, each followed by <c>_</c>, so two
        /// same-named interfaces nested in different types get distinct client names and hint names.
        /// </summary>
        /// <remarks>Not compared in Equals: it is determined by <see cref="InterfaceTypeName"/>.</remarks>
        public string ContainingTypesPrefix { get; }
        public ImmutableArray<RpcMethodModel> Methods { get; }

        public RpcServiceModel(string interfaceName, string interfaceTypeName, string namespaceName, string containingTypesPrefix, ImmutableArray<RpcMethodModel> methods)
        {
            this.InterfaceName = interfaceName;
            this.InterfaceTypeName = interfaceTypeName;
            this.NamespaceName = namespaceName;
            this.ContainingTypesPrefix = containingTypesPrefix;
            this.Methods = methods;
        }

        public bool Equals(RpcServiceModel other)
        {
            if (this.InterfaceName != other.InterfaceName || this.InterfaceTypeName != other.InterfaceTypeName || this.NamespaceName != other.NamespaceName)
            {
                return false;
            }

            return Internal.ModelEquality.SequenceEqual(this.Methods, other.Methods);
        }
        public override bool Equals(object obj) => obj is RpcServiceModel other && this.Equals(other);
        public override int GetHashCode()
        {
            int hash = (this.InterfaceName, this.InterfaceTypeName, this.NamespaceName).GetHashCode();
            if (!this.Methods.IsDefaultOrEmpty)
            {
                foreach (RpcMethodModel m in this.Methods)
                {
                    hash = (hash * 397) ^ m.GetHashCode();
                }
            }

            return hash;
        }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // A generic interface (or one nested in a generic type) has no closed type to register a client factory
        // for, and a client emitted for it would refer to unbound type parameters, so it is reported and skipped.
        IncrementalValuesProvider<(string Name, Location Location)> genericRpcServices = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KnownNames.RpcServiceAttributeMetadataName,
                predicate: static (node, _) => node is InterfaceDeclarationSyntax,
                transform: static (ctx, _) => ((INamedTypeSymbol)ctx.TargetSymbol).IsGenericType
                    ? (Name: ctx.TargetSymbol.ToDisplayString(), Location: ctx.TargetSymbol.Locations[0])
                    : (Name: null!, Location: null!))
            .Where(static g => g.Name is not null);

        context.RegisterSourceOutput(genericRpcServices, static (spc, generic) => spc.ReportDiagnostic(Diagnostic.Create(
            GeneratorDiagnosticDescriptors.RpcServiceGenericInterfaceNotSupported,
            generic.Location,
            generic.Name)));

        IncrementalValuesProvider<RpcServiceModel> rpcServiceDeclarations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KnownNames.RpcServiceAttributeMetadataName,
                predicate: static (node, _) => node is InterfaceDeclarationSyntax,
                transform: static (ctx, _) => GetRpcServiceModel(ctx))
            .Where(static m => m.InterfaceName != null); // filter invalid

        // Collected so client class names and hint names can be checked against each other: two interfaces
        // such as IChat and Chat both map to Chat_RpcClient, and a duplicate hint name makes the generator throw.
        context.RegisterSourceOutput(rpcServiceDeclarations.Collect(), static (spc, models) => Execute(spc, models));
    }

    private static RpcServiceModel GetRpcServiceModel(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol || symbol.IsGenericType)
        {
            return default;
        }

        string interfaceNamespace = symbol.ContainingNamespace.IsGlobalNamespace ? "" : symbol.ContainingNamespace.ToDisplayString();
        string interfaceName = symbol.Name;

        string containingTypesPrefix = "";
        for (INamedTypeSymbol? container = symbol.ContainingType; container is not null; container = container.ContainingType)
        {
            containingTypesPrefix = $"{container.Name}_{containingTypesPrefix}";
        }

        ImmutableArray<RpcMethodModel>.Builder methods = ImmutableArray.CreateBuilder<RpcMethodModel>();
        HashSet<string> seenSignatures = new(StringComparer.Ordinal);

        foreach (INamedTypeSymbol iface in new[] { symbol }.Concat(symbol.AllInterfaces))
        {
            foreach (ISymbol member in iface.GetMembers())
            {
                if (member is not IMethodSymbol method || method.MethodKind != MethodKind.Ordinary)
                {
                    continue;
                }

                string sig = $"{method.Name}({string.Join(",", method.Parameters.Select(static p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))})";
                if (!seenSignatures.Add(sig))
                {
                    continue;
                }

                string returnType = method.ReturnType.ToDisplayString(s_fullyQualifiedNullableFormat);
                string genericArgument = "";
                if (method.ReturnType is INamedTypeSymbol namedReturn && namedReturn.TypeArguments.Length > 0)
                {
                    // Kept fully qualified: the client is emitted in the interface's namespace, where a partly
                    // qualified name such as Lobby.Packets.Pong can bind to a type that shadows its first part.
                    genericArgument = namedReturn.TypeArguments[0].ToDisplayString(s_fullyQualifiedNullableFormat);
                }

                ImmutableArray<RpcParameterModel>.Builder parameters = ImmutableArray.CreateBuilder<RpcParameterModel>();
                for (int i = 0; i < method.Parameters.Length; i++)
                {
                    IParameterSymbol param = method.Parameters[i];

                    // The generated file is #nullable enable, where an oblivious reference type (declared with nullable
                    // disabled) reads as non-nullable, so its `= null` default would warn (CS8625); annotate it instead.
                    ITypeSymbol declaredType = param.HasExplicitDefaultValue && param.ExplicitDefaultValue is null &&
                                               param.Type.IsReferenceType && param.Type.NullableAnnotation == NullableAnnotation.None
                        ? param.Type.WithNullableAnnotation(NullableAnnotation.Annotated)
                        : param.Type;

                    // The ref modifier is part of the signature: without it the client method does not implement the
                    // interface method (CS0535), so it is kept in front of the declared type.
#pragma warning disable IDE0072 // Add missing cases: None and Out need no modifier here.
                    string refModifier = param.RefKind switch
                    {
                        RefKind.In => "in ",
                        RefKind.Ref => "ref ",
                        RefKind.RefReadOnlyParameter => "ref readonly ",
                        _ => ""
                    };
#pragma warning restore IDE0072 // Add missing cases
                    string paramType = refModifier + declaredType.ToDisplayString(s_fullyQualifiedNullableFormat);
                    // A keyword name such as @event must keep its verbatim prefix in the generated client.
                    string paramName = SerializationMember.AccessName(param);
                    string defaultVal = param.HasExplicitDefaultValue
                        ? FormatDefaultValue(param)
                        : "";
                    RpcParameterKind kind = i == 0 ? RpcParameterKind.Packet : ClassifyParameter(param.Type);
                    parameters.Add(new RpcParameterModel(paramType, paramName, defaultVal, kind));
                }

                string explicitInterface = "";
                string typeParameters = "";
                string constraintClauses = "";
                if (method.IsGenericMethod)
                {
                    // A generic method cannot be implemented by a plain method that names its type parameters without
                    // declaring them, and restating every constraint is error-prone, so it is implemented explicitly:
                    // an explicit implementation inherits the constraints and restates only class or default, which
                    // decide what T? means in its signature.
                    explicitInterface = iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    typeParameters = $"<{string.Join(", ", method.TypeParameters.Select(static t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))}>";
                    constraintClauses = string.Concat(method.TypeParameters
                        .Where(static t => !t.HasValueTypeConstraint && !t.HasUnmanagedTypeConstraint)
                        .Select(static t => t.HasReferenceTypeConstraint
                            ? $" where {t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} : class{(t.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "?" : "")}"
                            : $" where {t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} : default"));
                }

                methods.Add(new RpcMethodModel(method.Name, returnType, genericArgument, parameters.ToImmutable(), explicitInterface, typeParameters, constraintClauses));
            }
        }

        return new RpcServiceModel(interfaceName, symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), interfaceNamespace, containingTypesPrefix, methods.ToImmutable());
    }

    private static void Execute(SourceProductionContext context, ImmutableArray<RpcServiceModel> models)
    {
        // Ordered by interface so the names given to colliding clients do not depend on declaration order.
        RpcServiceModel[] ordered = [.. models.OrderBy(static m => m.InterfaceTypeName, StringComparer.Ordinal)];
        string[] classNames = [.. ordered.Select(static m => GetClientClassName(m))];

        // Clients whose names collide in one namespace each get a numeric suffix. Every unsuffixed name ends in
        // "_RpcClient", so a suffixed name cannot collide with another client's; names that do not collide are kept.
        foreach (IGrouping<(string, string), int> group in Enumerable.Range(0, ordered.Length)
                     .GroupBy(i => (ordered[i].NamespaceName, classNames[i]))
                     .Where(static g => g.Count() > 1))
        {
            int suffix = 1;
            foreach (int i in group)
            {
                classNames[i] += suffix++.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        string[] hintNames = new string[ordered.Length];
        for (int i = 0; i < ordered.Length; i++)
        {
            string nsPrefix = string.IsNullOrEmpty(ordered[i].NamespaceName)
                ? ""
                : ordered[i].NamespaceName.Replace('.', '_') + "_";
            hintNames[i] = nsPrefix + classNames[i];
        }

        // Hint names must be unique ignoring case, and namespaces such as A.B and A_B give the same prefix.
        foreach (IGrouping<string, int> group in Enumerable.Range(0, ordered.Length)
                     .GroupBy(i => hintNames[i], StringComparer.OrdinalIgnoreCase)
                     .Where(static g => g.Count() > 1))
        {
            int suffix = 1;
            foreach (int i in group)
            {
                hintNames[i] += "." + suffix++.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        for (int i = 0; i < ordered.Length; i++)
        {
            EmitClient(context, ordered[i], classNames[i], hintNames[i]);
        }
    }

    private static string GetClientClassName(RpcServiceModel model)
    {
        string className = $"{model.InterfaceName}_RpcClient";
        string cleanInterfaceName = model.InterfaceName.StartsWith("I") ? model.InterfaceName.Substring(1) : model.InterfaceName;
        if (model.InterfaceName.StartsWith("I") && model.InterfaceName.Length > 1 && char.IsUpper(model.InterfaceName[1]))
        {
            className = $"{cleanInterfaceName}_RpcClient";
        }

        return model.ContainingTypesPrefix + className;
    }

    private static void EmitClient(SourceProductionContext context, RpcServiceModel model, string className, string hintName)
    {
        StringBuilder sb = new();
        _ = sb.AppendLine("// <auto-generated/>");
        _ = sb.AppendLine();
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        _ = sb.AppendLine("using System;");
        _ = sb.AppendLine("using System.Threading;");
        _ = sb.AppendLine("using System.Threading.Tasks;");
        _ = sb.AppendLine("using Nalix.SDK.Transport;");
        _ = sb.AppendLine("using Nalix.SDK.Transport.Rpc;");
        _ = sb.AppendLine("using Nalix.SDK.Transport.Extensions;");
        _ = sb.AppendLine("using Nalix.SDK.Options;");
        _ = sb.AppendLine();

        if (!string.IsNullOrEmpty(model.NamespaceName))
        {
            _ = sb.AppendLine($"namespace {model.NamespaceName}");
            _ = sb.AppendLine("{");
        }

        _ = sb.AppendLine($"    /// <summary>");
        _ = sb.AppendLine($"    /// Auto-generated RPC client for <see cref=\"{model.InterfaceTypeName}\"/>.");
        _ = sb.AppendLine($"    /// </summary>");
        _ = sb.AppendLine($"    internal sealed class {className} : {model.InterfaceTypeName}");
        _ = sb.AppendLine($"    {{");
        _ = sb.AppendLine($"        private readonly ITransportSession _session;");
        _ = sb.AppendLine();
        _ = sb.AppendLine($"        public {className}(ITransportSession session)");
        _ = sb.AppendLine($"        {{");
        _ = sb.AppendLine($"            _session = session;");
        _ = sb.AppendLine($"        }}");
        _ = sb.AppendLine();

        foreach (RpcMethodModel method in model.Methods)
        {
            GenerateMethod(context, model.InterfaceName, sb, method);
        }

        _ = sb.AppendLine($"    }}");
        _ = sb.AppendLine();

        // Generate ModuleInitializer to register the factory
        _ = sb.AppendLine($"    internal static class {className}Initializer");
        _ = sb.AppendLine($"    {{");
        _ = sb.AppendLine($"        [System.Runtime.CompilerServices.ModuleInitializer]");
        _ = sb.AppendLine($"        public static void Initialize()");
        _ = sb.AppendLine($"        {{");
        _ = sb.AppendLine($"            Nalix.SDK.Transport.Extensions.RpcExtensions.RegisterFactory(typeof({model.InterfaceTypeName}), session => new {className}(session));");
        _ = sb.AppendLine($"        }}");
        _ = sb.AppendLine($"    }}");

        if (!string.IsNullOrEmpty(model.NamespaceName))
        {
            _ = sb.AppendLine("}");
        }

        context.AddSource($"{hintName}.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static string StripGlobalPrefix(string typeName)
        => typeName.StartsWith("global::") ? typeName.Substring("global::".Length) : typeName;

    private static RpcParameterKind ClassifyParameter(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol nullable &&
            nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nullable.TypeArguments.Length == 1)
        {
            ITypeSymbol inner = nullable.TypeArguments[0];
            if (inner.SpecialType == SpecialType.System_Boolean)
            {
                return RpcParameterKind.Encrypt;
            }

            if (IsPredicateFunc(inner))
            {
                return RpcParameterKind.Predicate;
            }
        }

        if (IsPredicateFunc(type))
        {
            return RpcParameterKind.Predicate;
        }

        string fqName = type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fqName switch
        {
            "global::System.Threading.CancellationToken" => RpcParameterKind.CancellationToken,
            "global::Nalix.SDK.Options.RequestOptions" => RpcParameterKind.RequestOptions,
            _ => RpcParameterKind.Other
        };
    }

    private static bool IsPredicateFunc(ITypeSymbol type) =>
        type is INamedTypeSymbol fn &&
        fn.TypeArguments.Length == 2 &&
        fn.TypeArguments[1].SpecialType == SpecialType.System_Boolean &&
        fn.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Func<T, TResult>";

    private static string FormatDefaultValue(IParameterSymbol param)
    {
        object? val = param.ExplicitDefaultValue;
        if (val is null)
        {
            return param.Type.IsValueType && param.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T
                ? "default"
                : "null";
        }

        if (val is bool b)
        {
            return b ? "true" : "false";
        }

        if (val is string s)
        {
            return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s, quote: true);
        }

        if (val is char c)
        {
            return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(c, quote: true);
        }

        if (param.Type.TypeKind == TypeKind.Enum)
        {
            return $"({param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture)}";
        }

        return Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture) ?? "default";
    }

    private static void GenerateMethod(SourceProductionContext context, string interfaceName, StringBuilder sb, RpcMethodModel method)
    {
        List<string> parameters = new();

        // Strip a leading `global::` before comparing return-type strings — Roslyn's
        // ToDisplayString() output is not guaranteed to omit it, and a raw `==`/`StartsWith`
        // against an unqualified literal would silently fail to match (see the
        // PacketHandlerGenerator.cs `global::` fragility fixed previously).
        string returnType = StripGlobalPrefix(method.ReturnType);

        bool isValueTask = returnType is "System.Threading.Tasks.ValueTask" or "ValueTask";
        bool isGenericValueTask = returnType.StartsWith("System.Threading.Tasks.ValueTask<") || returnType.StartsWith("ValueTask<");
        bool isRpcCall = returnType.StartsWith("Nalix.SDK.Transport.Rpc.RpcCall");
        bool isRpcStream = returnType.StartsWith("Nalix.SDK.Transport.Rpc.RpcStream");
        bool isTask = returnType is "System.Threading.Tasks.Task" or "Task";
        bool isGenericTask = returnType.StartsWith("System.Threading.Tasks.Task<") || returnType.StartsWith("Task<");

        string? packetArg = null;
        string? encryptArg = null;
        string? ctArg = null;
        string? optionsArg = null;
        string? predicateArg = null;

        bool isExplicit = !string.IsNullOrEmpty(method.ExplicitInterface);

        foreach (RpcParameterModel param in method.Parameters)
        {
            string paramDecl = $"{param.Type} {param.Name}";

            // An explicit implementation's default values are never used (CS1066), so it takes none.
            if (!isExplicit && !string.IsNullOrEmpty(param.DefaultValue))
            {
                paramDecl += $" = {param.DefaultValue}";
            }

            parameters.Add(paramDecl);

            switch (param.Kind)
            {
                case RpcParameterKind.Packet:
                    packetArg ??= param.Name;
                    break;
                case RpcParameterKind.Encrypt:
                    encryptArg = param.Name;
                    break;
                case RpcParameterKind.CancellationToken:
                    ctArg = param.Name;
                    break;
                case RpcParameterKind.RequestOptions:
                    optionsArg = param.Name;
                    break;
                case RpcParameterKind.Predicate:
                    predicateArg = param.Name;
                    break;
                case RpcParameterKind.Other:
                default:
                    break;
            }
        }

        // A keyword name such as @event must keep its verbatim prefix in the generated client.
        string methodSignature = isExplicit
            ? $"        {method.ReturnType} {method.ExplicitInterface}.{SerializationMember.AccessName(method.Name)}{method.TypeParameters}({string.Join(", ", parameters)}){method.ConstraintClauses}"
            : $"        public {method.ReturnType} {SerializationMember.AccessName(method.Name)}({string.Join(", ", parameters)})";
        _ = sb.AppendLine(methodSignature);
        _ = sb.AppendLine($"        {{");

        string encryptPass = encryptArg ?? "null";
        string ctPass = ctArg ?? "default";
        string optPass = optionsArg ?? "null";
        string predPass = predicateArg ?? "null";
        string effectiveOptPass = encryptArg is not null
            ? $"({encryptArg} is bool __encrypt ? ({optPass} ?? RequestOptions.Default).WithEncrypt(__encrypt) : {optPass})"
            : optPass;

        // A send-only call has no request to carry the options, so their Encrypt setting is forwarded
        // directly; an explicit bool? encrypt argument still wins, as it does for request calls.
        string sendEncryptPass = optionsArg is null
            ? encryptPass
            : (encryptArg is null ? $"{optionsArg}?.Encrypt" : $"{encryptArg} ?? {optionsArg}?.Encrypt");

        if (isValueTask)
        {
            _ = sb.AppendLine($"            return new ValueTask(_session.SendAsync({packetArg}, encrypt: {sendEncryptPass}, ct: {ctPass}));");
        }
        else if (isTask)
        {
            _ = sb.AppendLine($"            return _session.SendAsync({packetArg}, encrypt: {sendEncryptPass}, ct: {ctPass});");
        }
        else if (isGenericValueTask)
        {
            _ = sb.AppendLine($"            return _session.RequestAsync<{method.GenericArgument}>({packetArg}, {effectiveOptPass}, {predPass}, {ctPass});");
        }
        else if (isGenericTask)
        {
            _ = sb.AppendLine($"            return _session.RequestAsync<{method.GenericArgument}>({packetArg}, {effectiveOptPass}, {predPass}, {ctPass}).AsTask();");
        }
        else if (isRpcCall || isRpcStream)
        {
            string genericArgs = string.IsNullOrEmpty(method.GenericArgument) ? "" : $"<{method.GenericArgument}>";
            string typeName = isRpcCall ? "RpcCall" : "RpcStream";
            _ = sb.AppendLine($"            return new {typeName}{genericArgs}(_session, {packetArg}, {effectiveOptPass}, {predPass}, {ctPass});");
        }
        else
        {
            context.ReportDiagnostic(Diagnostic.Create(
                GeneratorDiagnosticDescriptors.RpcServiceUnsupportedGeneratedReturnType,
                Location.None,
                method.Name,
                interfaceName,
                method.ReturnType));
            _ = sb.AppendLine($"            throw new global::System.NotSupportedException(\"Unsupported RPC return type '{method.ReturnType}' for method '{method.Name}'.\");");
        }

        _ = sb.AppendLine($"        }}");
        _ = sb.AppendLine();
    }
}
