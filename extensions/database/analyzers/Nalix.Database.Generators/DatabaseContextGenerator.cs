// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Nalix.Database.Generators.Internal;

namespace Nalix.Database.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class DatabaseContextGenerator : IIncrementalGenerator
{
    public readonly struct ContextTableModel : IEquatable<ContextTableModel>
    {
        public string PropertyName { get; }
        public string KeyTypeFullName { get; }
        public string RowTypeFullName { get; }
        public bool AutoInitializeInConstructor { get; }

        public ContextTableModel(
            string propertyName,
            string keyTypeFullName,
            string rowTypeFullName,
            bool autoInitializeInConstructor)
        {
            this.PropertyName = propertyName;
            this.KeyTypeFullName = keyTypeFullName;
            this.RowTypeFullName = rowTypeFullName;
            this.AutoInitializeInConstructor = autoInitializeInConstructor;
        }

        public bool Equals(ContextTableModel other)
            => this.PropertyName == other.PropertyName &&
               this.KeyTypeFullName == other.KeyTypeFullName &&
               this.RowTypeFullName == other.RowTypeFullName &&
               this.AutoInitializeInConstructor == other.AutoInitializeInConstructor;

        public override bool Equals(object? obj) => obj is ContextTableModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.PropertyName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.PropertyName);
                hash = (hash * 397) ^ (this.KeyTypeFullName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.KeyTypeFullName));
                hash = (hash * 397) ^ (this.RowTypeFullName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.RowTypeFullName));
                hash = (hash * 397) ^ (this.AutoInitializeInConstructor ? 1 : 0);
                return hash;
            }
        }
    }

    public readonly struct ContextModel : IEquatable<ContextModel>
    {
        public string NamespaceName { get; }
        public string ClassName { get; }
        public string AccessibilityKeyword { get; }
        public string SealedKeyword { get; }
        public bool HasThreeArgConstructor { get; }
        public ImmutableArray<ContextTableModel> Tables { get; }

        public ContextModel(
            string namespaceName,
            string className,
            string accessibilityKeyword,
            string sealedKeyword,
            bool hasThreeArgConstructor,
            ImmutableArray<ContextTableModel> tables)
        {
            this.NamespaceName = namespaceName;
            this.ClassName = className;
            this.AccessibilityKeyword = accessibilityKeyword;
            this.SealedKeyword = sealedKeyword;
            this.HasThreeArgConstructor = hasThreeArgConstructor;
            this.Tables = tables;
        }

        public bool Equals(ContextModel other)
        {
            if (this.NamespaceName != other.NamespaceName ||
                this.ClassName != other.ClassName ||
                this.AccessibilityKeyword != other.AccessibilityKeyword ||
                this.SealedKeyword != other.SealedKeyword ||
                this.HasThreeArgConstructor != other.HasThreeArgConstructor ||
                this.Tables.IsDefault != other.Tables.IsDefault)
            {
                return false;
            }

            if (this.Tables.IsDefault)
            {
                return true;
            }

            if (this.Tables.Length != other.Tables.Length)
            {
                return false;
            }

            for (int i = 0; i < this.Tables.Length; i++)
            {
                if (!this.Tables[i].Equals(other.Tables[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is ContextModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.NamespaceName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.NamespaceName);
                hash = (hash * 397) ^ (this.ClassName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.ClassName));
                return hash;
            }
        }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ContextModel> contexts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorKnownNames.DatabaseContextAttributeMetadataName,
                predicate: static (node, _) => node is ClassDeclarationSyntax classSyntax &&
                                               classSyntax.Modifiers.Any(SyntaxKind.PartialKeyword),
                transform: static (ctx, _) => ExtractModel(ctx))
            .Where(static model => !string.IsNullOrEmpty(model.ClassName));

        context.RegisterSourceOutput(contexts, static (spc, model) => EmitContext(spc, model));
    }

    private static ContextModel ExtractModel(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind != TypeKind.Class ||
            symbol.ContainingType is not null ||
            symbol.IsGenericType)
        {
            return default;
        }

        Compilation compilation = context.SemanticModel.Compilation;
        INamedTypeSymbol? dbContextBase = compilation.GetTypeByMetadataName(GeneratorKnownNames.DatabaseContextMetadataName);
        INamedTypeSymbol? dbTableOpen = compilation.GetTypeByMetadataName(GeneratorKnownNames.DatabaseTableMetadataName);
        if (dbContextBase is null || dbTableOpen is null || !InheritsFrom(symbol, dbContextBase))
        {
            return default;
        }

        string accessibility = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(accessibility))
        {
            return default;
        }

        string ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();

        INamedTypeSymbol? dbDataSourceSym = compilation.GetTypeByMetadataName("Nalix.Database.DatabaseDataSource");
        INamedTypeSymbol? dbPartitionSym = compilation.GetTypeByMetadataName("Nalix.Database.Concurrency.DatabasePartition");
        bool hasThreeArgCtor = false;
        ImmutableArray<IMethodSymbol> ctors = symbol.InstanceConstructors;
        for (int i = 0; i < ctors.Length; i++)
        {
            IMethodSymbol ctor = ctors[i];
            if (!ctor.IsImplicitlyDeclared &&
                ctor.Parameters.Length == 3 &&
                dbDataSourceSym is not null &&
                dbPartitionSym is not null &&
                SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, dbDataSourceSym) &&
                SymbolEqualityComparer.Default.Equals(ctor.Parameters[1].Type, dbPartitionSym) &&
                ctor.Parameters[2].Type.SpecialType == SpecialType.System_Boolean)
            {
                hasThreeArgCtor = true;
                break;
            }
        }

        ImmutableArray<ContextTableModel>.Builder tables = ImmutableArray.CreateBuilder<ContextTableModel>();
        ImmutableArray<ISymbol> members = symbol.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i] is not IPropertySymbol prop ||
                prop.DeclaredAccessibility != Accessibility.Public ||
                prop.IsStatic ||
                prop.IsIndexer)
            {
                continue;
            }

            if (prop.Type is INamedTypeSymbol propType &&
                propType.IsGenericType &&
                propType.TypeArguments.Length == 2 &&
                SymbolEqualityComparer.Default.Equals(propType.OriginalDefinition, dbTableOpen))
            {
                tables.Add(new ContextTableModel(
                    prop.Name,
                    propType.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    propType.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    IsGetterOnlyAutoProperty(prop)));
            }
        }

        return new ContextModel(
            ns,
            symbol.Name,
            accessibility,
            symbol.IsSealed ? " sealed" : string.Empty,
            hasThreeArgCtor,
            tables.ToImmutable());
    }

    private static void EmitContext(SourceProductionContext context, ContextModel model)
    {
        string escapedClassName = SchemaModelHelpers.EscapeIdentifier(model.ClassName);
        string readScopeName = SchemaModelHelpers.EscapeIdentifier($"{model.ClassName}ReadScope");
        string writeScopeName = SchemaModelHelpers.EscapeIdentifier($"{model.ClassName}WriteScope");

        StringBuilder sb = new(4096);
        _ = sb.AppendLine("// <auto-generated />");
        _ = sb.AppendLine("#pragma warning disable");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();

        if (!string.IsNullOrEmpty(model.NamespaceName))
        {
            _ = sb.Append("namespace ").Append(SchemaModelHelpers.EscapeNamespace(model.NamespaceName)).AppendLine(";");
            _ = sb.AppendLine();
        }

        // ReadScope
        _ = sb.Append(model.AccessibilityKeyword).Append(" readonly struct ").AppendLine(readScopeName);
        _ = sb.AppendLine("{");
        _ = sb.AppendLine("    private readonly global::Nalix.Database.ReadOnlySnapshot _snapshot;");
        _ = sb.Append("    internal ").Append(readScopeName)
            .AppendLine("(global::Nalix.Database.ReadOnlySnapshot snapshot) => _snapshot = snapshot;");
        _ = sb.AppendLine("    public global::Nalix.Database.ReadOnlySnapshot Snapshot => _snapshot;");
        for (int i = 0; i < model.Tables.Length; i++)
        {
            ContextTableModel t = model.Tables[i];
            _ = sb.Append("    public global::Nalix.Database.ReadTableSet<")
                .Append(t.KeyTypeFullName)
                .Append(", ")
                .Append(t.RowTypeFullName)
                .Append("> ")
                .Append(SchemaModelHelpers.EscapeIdentifier(t.PropertyName))
                .Append(" => _snapshot.Table<")
                .Append(t.KeyTypeFullName)
                .Append(", ")
                .Append(t.RowTypeFullName)
                .AppendLine(">();");
        }
        _ = sb.AppendLine("}");
        _ = sb.AppendLine();

        // WriteScope
        _ = sb.Append(model.AccessibilityKeyword).Append(" readonly struct ").AppendLine(writeScopeName);
        _ = sb.AppendLine("{");
        _ = sb.AppendLine("    private readonly global::Nalix.Database.DatabaseTransaction _transaction;");
        _ = sb.Append("    internal ").Append(writeScopeName)
            .AppendLine("(global::Nalix.Database.DatabaseTransaction transaction) => _transaction = transaction;");
        _ = sb.AppendLine("    public global::Nalix.Database.DatabaseTransaction Transaction => _transaction;");
        for (int i = 0; i < model.Tables.Length; i++)
        {
            ContextTableModel t = model.Tables[i];
            _ = sb.Append("    public global::Nalix.Database.TableSet<")
                .Append(t.KeyTypeFullName)
                .Append(", ")
                .Append(t.RowTypeFullName)
                .Append("> ")
                .Append(SchemaModelHelpers.EscapeIdentifier(t.PropertyName))
                .Append(" => _transaction.Table<")
                .Append(t.KeyTypeFullName)
                .Append(", ")
                .Append(t.RowTypeFullName)
                .AppendLine(">();");
        }
        _ = sb.AppendLine("}");
        _ = sb.AppendLine();

        // Partial Context
        _ = sb.Append(model.AccessibilityKeyword).Append(model.SealedKeyword).Append(" partial class ").Append(escapedClassName)
            .Append(" : global::Nalix.Database.IDatabaseContext<").Append(escapedClassName).AppendLine(">");
        _ = sb.AppendLine("{");

        if (!model.HasThreeArgConstructor)
        {
            _ = sb.Append("    public ").Append(escapedClassName)
                .AppendLine("(global::Nalix.Database.DatabaseDataSource dataSource, " +
                    "global::Nalix.Database.Concurrency.DatabasePartition? partition = null, bool ownsDataSource = false)");
            _ = sb.AppendLine("        : base(dataSource, partition, ownsDataSource)");
            _ = sb.AppendLine("    {");
            for (int i = 0; i < model.Tables.Length; i++)
            {
                ContextTableModel t = model.Tables[i];
                if (t.AutoInitializeInConstructor)
                {
                    _ = sb.Append("        this.").Append(SchemaModelHelpers.EscapeIdentifier(t.PropertyName))
                        .Append(" = this.Set<").Append(t.KeyTypeFullName).Append(", ").Append(t.RowTypeFullName).AppendLine(">();");
                }
            }
            _ = sb.AppendLine("    }");
            _ = sb.AppendLine();
        }

        _ = sb.AppendLine("    public static void ConfigureTables(global::Nalix.Database.DatabaseDataSourceBuilder builder)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(builder);");
        for (int i = 0; i < model.Tables.Length; i++)
        {
            ContextTableModel t = model.Tables[i];
            _ = sb.Append("        _ = builder.RegisterTable<")
                .Append(t.KeyTypeFullName)
                .Append(", ")
                .Append(t.RowTypeFullName)
                .AppendLine(">();");
        }
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public static ").Append(escapedClassName)
            .AppendLine(" CreateInstance(global::Nalix.Database.DatabaseDataSource dataSource, " +
                "global::Nalix.Database.Concurrency.DatabasePartition? partition, bool ownsDataSource)");
        _ = sb.Append("        => new ").Append(escapedClassName).AppendLine("(dataSource, partition, ownsDataSource);");
        _ = sb.AppendLine();

        _ = sb.Append("    public static ").Append(escapedClassName)
            .AppendLine(" Create(global::System.Action<global::Nalix.Database.DatabaseDataSourceBuilder>? configure = null)");
        _ = sb.Append("        => global::Nalix.Database.DatabaseContext.Create<").Append(escapedClassName).AppendLine(">(configure);");
        _ = sb.AppendLine();

        // Read overloads
        _ = sb.Append("    public void Read(global::System.Action<").Append(readScopeName).AppendLine("> reader)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(reader);");
        _ = sb.Append("        this.DataSource.Read(reader, static (snap, cb) => { cb(new ")
            .Append(readScopeName)
            .AppendLine("(snap)); return 0; });");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public TResult Read<TResult>(global::System.Func<").Append(readScopeName).AppendLine(", TResult> reader)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(reader);");
        _ = sb.Append("        return this.DataSource.Read(reader, static (snap, cb) => cb(new ")
            .Append(readScopeName)
            .AppendLine("(snap)));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public TResult Read<TState, TResult>(TState state, global::System.Func<")
            .Append(readScopeName).AppendLine(", TState, TResult> reader)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(reader);");
        _ = sb.Append("        return this.DataSource.Read((state, reader), static (snap, s) => s.reader(new ")
            .Append(readScopeName)
            .AppendLine("(snap), s.state));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // SaveChanges overloads
        _ = sb.Append("    public global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber SaveChanges(global::System.Action<")
            .Append(writeScopeName).AppendLine("> work)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(work);");
        _ = sb.Append("        return this.DataSource.ExecuteTransaction(work, static (tx, cb) => cb(new ")
            .Append(writeScopeName)
            .AppendLine("(tx)));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber SaveChanges<TState>(" +
                "TState state, global::System.Action<")
            .Append(writeScopeName)
            .AppendLine(", TState> work)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(work);");
        _ = sb.Append("        return this.DataSource.ExecuteTransaction((state, work), static (tx, s) => s.work(new ")
            .Append(writeScopeName)
            .AppendLine("(tx), s.state));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public TResult SaveChanges<TResult>(global::System.Func<")
            .Append(writeScopeName)
            .AppendLine(", TResult> work, out global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber committedLsn)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(work);");
        _ = sb.Append("        return this.DataSource.ExecuteTransaction(work, static (tx, cb) => cb(new ")
            .Append(writeScopeName)
            .AppendLine("(tx)), out committedLsn);");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // SaveChangesAsync overloads
        _ = sb.Append("    public global::System.Threading.Tasks.ValueTask<global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber> " +
                "SaveChangesAsync(global::System.Action<")
            .Append(writeScopeName)
            .AppendLine("> work, global::System.Threading.CancellationToken cancellationToken = default)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        cancellationToken.ThrowIfCancellationRequested();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(work);");
        _ = sb.AppendLine("        return this.Partition is { } part");
        _ = sb.Append("            ? part.ExecuteAsync(work, static (tx, cb) => cb(new ")
            .Append(writeScopeName)
            .AppendLine("(tx)), cancellationToken)");
        _ = sb.AppendLine("            : global::System.Threading.Tasks.ValueTask.FromResult(this.SaveChanges(work));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public global::System.Threading.Tasks.ValueTask<global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber> " +
                "SaveChangesAsync<TState>(TState state, global::System.Action<")
            .Append(writeScopeName)
            .AppendLine(", TState> work, global::System.Threading.CancellationToken cancellationToken = default)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        cancellationToken.ThrowIfCancellationRequested();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(work);");
        _ = sb.AppendLine("        return this.Partition is { } part");
        _ = sb.Append("            ? part.ExecuteAsync((state, work), static (tx, s) => s.work(new ")
            .Append(writeScopeName)
            .AppendLine("(tx), s.state), cancellationToken)");
        _ = sb.AppendLine("            : global::System.Threading.Tasks.ValueTask.FromResult(this.SaveChanges(state, work));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        _ = sb.Append("    public global::System.Threading.Tasks.ValueTask<(global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber Lsn, " +
                "TResult Result)> SaveChangesAsync<TState, TResult>(TState state, global::System.Func<")
            .Append(writeScopeName)
            .AppendLine(", TState, TResult> work, global::System.Threading.CancellationToken cancellationToken = default)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        this.ThrowIfDisposed();");
        _ = sb.AppendLine("        cancellationToken.ThrowIfCancellationRequested();");
        _ = sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(work);");
        _ = sb.AppendLine("        if (this.Partition is { } part)");
        _ = sb.AppendLine("        {");
        _ = sb.Append("            return part.ExecuteAsync((state, work), static (tx, s) => s.work(new ")
            .Append(writeScopeName)
            .AppendLine("(tx), s.state), cancellationToken);");
        _ = sb.AppendLine("        }");
        _ = sb.Append("        TResult res = this.DataSource.ExecuteTransaction((state, work), static (tx, s) => s.work(new ")
            .Append(writeScopeName)
            .AppendLine("(tx), s.state), out global::Nalix.Database.Abstractions.Primitives.LogSequenceNumber lsn);");
        _ = sb.AppendLine("        return global::System.Threading.Tasks.ValueTask.FromResult((lsn, res));");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");

        string hintPrefix = (string.IsNullOrEmpty(model.NamespaceName)
            ? model.ClassName
            : $"{model.NamespaceName}.{model.ClassName}").Replace("@", string.Empty);
        context.AddSource($"{hintPrefix}.DatabaseContext.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        INamedTypeSymbol? current = type.BaseType;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool IsGetterOnlyAutoProperty(IPropertySymbol prop)
    {
        if (prop.SetMethod is not null)
        {
            return false;
        }

        ImmutableArray<SyntaxReference> refs = prop.DeclaringSyntaxReferences;
        for (int i = 0; i < refs.Length; i++)
        {
            if (refs[i].GetSyntax() is PropertyDeclarationSyntax propSyntax &&
                propSyntax.ExpressionBody is null &&
                propSyntax.Initializer is null &&
                propSyntax.AccessorList is { } accessors)
            {
                for (int a = 0; a < accessors.Accessors.Count; a++)
                {
                    AccessorDeclarationSyntax acc = accessors.Accessors[a];
                    if (acc.IsKind(SyntaxKind.GetAccessorDeclaration) &&
                        acc.Body is null &&
                        acc.ExpressionBody is null)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
