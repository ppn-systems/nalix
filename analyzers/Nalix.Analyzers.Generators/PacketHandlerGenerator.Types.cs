// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Generators;

public sealed partial class PacketHandlerGenerator
{
    public readonly struct ScopeParameterModel : IEquatable<ScopeParameterModel>
    {
        public string Name { get; }
        public string TypeFullyQualifiedStr { get; }
        public bool IsNullable { get; }
        public bool IsFromScope { get; }

        public ScopeParameterModel(string name, string typeFullyQualifiedStr, bool isNullable, bool isFromScope)
        {
            this.Name = name;
            this.TypeFullyQualifiedStr = typeFullyQualifiedStr;
            this.IsNullable = isNullable;
            this.IsFromScope = isFromScope;
        }

        public bool Equals(ScopeParameterModel other) =>
            this.Name == other.Name &&
            this.TypeFullyQualifiedStr == other.TypeFullyQualifiedStr &&
            this.IsNullable == other.IsNullable &&
            this.IsFromScope == other.IsFromScope;

        public override bool Equals(object obj) => obj is ScopeParameterModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.Name?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.TypeFullyQualifiedStr?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsNullable.GetHashCode();
                hash = (hash * 23) + this.IsFromScope.GetHashCode();
                return hash;
            }
        }
    }

    public enum HandlerReturnKind
    {
        Void,
        NonGenericValueTask,
        GenericValueTask,
        NonGenericTask,
        GenericTask,
        AsyncEnumerable,
        SyncValue
    }

    public readonly struct HandlerMethodModel : IEquatable<HandlerMethodModel>
    {
        public string MethodName { get; }
        public bool IsStatic { get; }
        public ushort OpcodeVal { get; }
        public string ReturnTypeStr { get; }
        public string ExpectedPacketTypeStr { get; }
        public bool IsGenericContext { get; }
        public string? PacketTypeStr { get; }
        public string MetadataExpr { get; }
        public bool ReturnsTaskOrValueTask { get; }
        public bool ReturnsVoid { get; }
        public bool ReturnsAsyncEnumerable { get; }
        public HandlerReturnKind ReturnKind { get; }
        public ImmutableArray<ScopeParameterModel> ScopeParameters { get; }

        public HandlerMethodModel(
            string methodName, bool isStatic, ushort opcodeVal, string returnTypeStr,
            string expectedPacketTypeStr, bool isGenericContext, string? packetTypeStr,
            string metadataExpr, bool returnsTaskOrValueTask, bool returnsVoid,
            bool returnsAsyncEnumerable, HandlerReturnKind returnKind,
            ImmutableArray<ScopeParameterModel> scopeParameters)
        {
            this.MethodName = methodName;
            this.IsStatic = isStatic;
            this.OpcodeVal = opcodeVal;
            this.ReturnTypeStr = returnTypeStr;
            this.ExpectedPacketTypeStr = expectedPacketTypeStr;
            this.IsGenericContext = isGenericContext;
            this.PacketTypeStr = packetTypeStr;
            this.MetadataExpr = metadataExpr;
            this.ReturnsTaskOrValueTask = returnsTaskOrValueTask;
            this.ReturnsVoid = returnsVoid;
            this.ReturnsAsyncEnumerable = returnsAsyncEnumerable;
            this.ReturnKind = returnKind;
            this.ScopeParameters = scopeParameters;
        }

        public bool Equals(HandlerMethodModel other) =>
            this.MethodName == other.MethodName &&
            this.IsStatic == other.IsStatic &&
            this.OpcodeVal == other.OpcodeVal &&
            this.ReturnTypeStr == other.ReturnTypeStr &&
            this.ExpectedPacketTypeStr == other.ExpectedPacketTypeStr &&
            this.IsGenericContext == other.IsGenericContext &&
            this.PacketTypeStr == other.PacketTypeStr &&
            this.MetadataExpr == other.MetadataExpr &&
            this.ReturnsTaskOrValueTask == other.ReturnsTaskOrValueTask &&
            this.ReturnsVoid == other.ReturnsVoid &&
            this.ReturnsAsyncEnumerable == other.ReturnsAsyncEnumerable &&
            this.ReturnKind == other.ReturnKind &&
            Internal.ModelEquality.SequenceEqual(this.ScopeParameters, other.ScopeParameters);

        public override bool Equals(object obj) => obj is HandlerMethodModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.MethodName?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsStatic.GetHashCode();
                hash = (hash * 23) + this.OpcodeVal.GetHashCode();
                hash = (hash * 23) + (this.ReturnTypeStr?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.ExpectedPacketTypeStr?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsGenericContext.GetHashCode();
                hash = (hash * 23) + (this.PacketTypeStr?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.MetadataExpr?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.ReturnsTaskOrValueTask.GetHashCode();
                hash = (hash * 23) + this.ReturnsVoid.GetHashCode();
                hash = (hash * 23) + this.ReturnsAsyncEnumerable.GetHashCode();
                hash = (hash * 23) + this.ReturnKind.GetHashCode();
                if (!this.ScopeParameters.IsDefaultOrEmpty)
                {
                    foreach (ScopeParameterModel p in this.ScopeParameters)
                    {
                        hash = (hash * 23) + p.GetHashCode();
                    }
                }
                return hash;
            }
        }
    }

    public readonly struct ControllerModel : IEquatable<ControllerModel>
    {
        public string FullyQualifiedName { get; }
        public string Name { get; }

        /// <summary>The keyword(s) that reopen the controller, such as <c>class</c> or <c>record</c>.</summary>
        public string Keyword { get; }
        public bool IsStatic { get; }
        public string NamespaceName { get; }
        public string GeneratedNamespace { get; }

        /// <summary>
        /// The types the controller is nested in, outermost first, each with the keyword(s) that reopen it
        /// (for example <c>record struct Outer</c>).
        /// </summary>
        public ImmutableArray<string> ContainingTypes { get; }
        public bool HasInjectedFields { get; }
        public ImmutableArray<string> InjectedMembersAssignments { get; }
        public ImmutableArray<HandlerMethodModel> Methods { get; }
        public ImmutableArray<Diagnostic> Diagnostics { get; }

        public ControllerModel(
            string fullyQualifiedName, string name, string keyword, bool isStatic, string namespaceName,
            string generatedNamespace, ImmutableArray<string> containingTypes, bool hasInjectedFields,
            ImmutableArray<string> injectedMembersAssignments,
            ImmutableArray<HandlerMethodModel> methods,
            ImmutableArray<Diagnostic> diagnostics)
        {
            this.FullyQualifiedName = fullyQualifiedName;
            this.Name = name;
            this.Keyword = keyword;
            this.IsStatic = isStatic;
            this.NamespaceName = namespaceName;
            this.GeneratedNamespace = generatedNamespace;
            this.ContainingTypes = containingTypes;
            this.HasInjectedFields = hasInjectedFields;
            this.InjectedMembersAssignments = injectedMembersAssignments;
            this.Methods = methods;
            this.Diagnostics = diagnostics;
        }

        public bool Equals(ControllerModel other)
        {
            if (this.FullyQualifiedName != other.FullyQualifiedName ||
                this.Name != other.Name ||
                this.Keyword != other.Keyword ||
                this.IsStatic != other.IsStatic ||
                this.NamespaceName != other.NamespaceName ||
                this.GeneratedNamespace != other.GeneratedNamespace ||
                this.HasInjectedFields != other.HasInjectedFields)
            {
                return false;
            }

            // The containing types are compared too: their keywords are not part of FullyQualifiedName.
            return Internal.ModelEquality.SequenceEqual(this.ContainingTypes, other.ContainingTypes)
                && Internal.ModelEquality.SequenceEqual(this.InjectedMembersAssignments, other.InjectedMembersAssignments)
                && Internal.ModelEquality.SequenceEqual(this.Methods, other.Methods)
                && Internal.ModelEquality.SequenceEqual(this.Diagnostics, other.Diagnostics);
        }

        public override bool Equals(object obj) => obj is ControllerModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.FullyQualifiedName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.Name?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsStatic.GetHashCode();
                if (!this.InjectedMembersAssignments.IsDefaultOrEmpty)
                {
                    foreach (string a in this.InjectedMembersAssignments)
                    {
                        hash = (hash * 23) + (a?.GetHashCode() ?? 0);
                    }
                }

                if (!this.Methods.IsDefaultOrEmpty)
                {
                    foreach (HandlerMethodModel m in this.Methods)
                    {
                        hash = (hash * 23) + m.GetHashCode();
                    }
                }

                if (!this.Diagnostics.IsDefaultOrEmpty)
                {
                    foreach (Diagnostic d in this.Diagnostics)
                    {
                        hash = (hash * 23) + (d?.GetHashCode() ?? 0);
                    }
                }

                return hash;
            }
        }
    }
}
