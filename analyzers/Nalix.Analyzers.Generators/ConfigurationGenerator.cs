// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Generators.Internal;

#pragma warning disable IDE0072 // Add missing cases

namespace Nalix.Analyzers.Generators;

/// <summary>
/// Generates AOT-safe configuration binding helpers for types derived from
/// <c>ConfigurationLoader</c>.
/// </summary>
[Generator]
public class ConfigurationGenerator : IIncrementalGenerator
{
    public readonly struct ConfigPropertyModel : IEquatable<ConfigPropertyModel>
    {
        public string Name { get; }
        public string IniMethod { get; }
        public string? Comment { get; }
        public bool IsString { get; }
        public bool IsEnum { get; }
        public ImmutableArray<string> ValidationSnippets { get; }

        public ConfigPropertyModel(string name, string iniMethod, string? comment, bool isString, bool isEnum, ImmutableArray<string> validationSnippets)
        {
            this.Name = name;
            this.IniMethod = iniMethod;
            this.Comment = comment;
            this.IsString = isString;
            this.IsEnum = isEnum;
            this.ValidationSnippets = validationSnippets;
        }

        public bool Equals(ConfigPropertyModel other)
        {
            if (this.Name != other.Name || this.IniMethod != other.IniMethod || this.Comment != other.Comment || this.IsString != other.IsString || this.IsEnum != other.IsEnum)
            {
                return false;
            }

            return Internal.ModelEquality.SequenceEqual(this.ValidationSnippets, other.ValidationSnippets);
        }
        public override bool Equals(object obj) => obj is ConfigPropertyModel other && this.Equals(other);
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.Name?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.IniMethod?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.Comment?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsString.GetHashCode();
                hash = (hash * 23) + this.IsEnum.GetHashCode();
                if (!this.ValidationSnippets.IsDefaultOrEmpty)
                {
                    foreach (string s in this.ValidationSnippets)
                    {
                        hash = (hash * 23) + (s?.GetHashCode() ?? 0);
                    }
                }

                return hash;
            }
        }
    }

    public readonly struct ConfigClassModel : IEquatable<ConfigClassModel>
    {
        public string HintName { get; }
        public string Namespace { get; }
        public string Name { get; }
        public string? SectionComment { get; }
        public ImmutableArray<string> NestingOpeners { get; }
        public ImmutableArray<ConfigPropertyModel> Properties { get; }

        /// <summary>The type to construct for declared defaults, or null when it cannot be constructed here.</summary>
        public string? DefaultsType { get; }

        public ConfigClassModel(string hintName, string @namespace, string name, string? sectionComment, ImmutableArray<string> nestingOpeners, ImmutableArray<ConfigPropertyModel> properties, string? defaultsType = null)
        {
            this.DefaultsType = defaultsType;
            this.HintName = hintName;
            this.Namespace = @namespace;
            this.Name = name;
            this.SectionComment = sectionComment;
            this.NestingOpeners = nestingOpeners;
            this.Properties = properties;
        }

        public bool Equals(ConfigClassModel other)
        {
            if (this.HintName != other.HintName || this.Namespace != other.Namespace || this.Name != other.Name || this.SectionComment != other.SectionComment || this.DefaultsType != other.DefaultsType)
            {
                return false;
            }

            return Internal.ModelEquality.SequenceEqual(this.NestingOpeners, other.NestingOpeners)
                && Internal.ModelEquality.SequenceEqual(this.Properties, other.Properties);
        }
        public override bool Equals(object obj) => obj is ConfigClassModel other && this.Equals(other);
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.HintName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.Namespace?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.Name?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.SectionComment?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.DefaultsType?.GetHashCode() ?? 0);
                if (!this.NestingOpeners.IsDefaultOrEmpty)
                {
                    foreach (string s in this.NestingOpeners)
                    {
                        hash = (hash * 23) + (s?.GetHashCode() ?? 0);
                    }
                }

                if (!this.Properties.IsDefaultOrEmpty)
                {
                    foreach (ConfigPropertyModel p in this.Properties)
                    {
                        hash = (hash * 23) + p.GetHashCode();
                    }
                }

                return hash;
            }
        }
    }

    /// <summary>
    /// Registers the incremental source-generation pipeline.
    /// </summary>
    /// <param name="context">The Roslyn incremental generator initialization context.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ConfigClassModel> configClasses = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (s, _) => s is ClassDeclarationSyntax c && c.BaseList != null,
                transform: static (ctx, _) => GetTargetModel(ctx))
            .Where(static m => m.Name != null);

        context.RegisterSourceOutput(configClasses, static (spc, source) => Execute(source, spc));
    }

    /// <summary>
    /// The type's own name with its type parameter list (<c>Settings&lt;T&gt;</c>): a generic configuration class
    /// reopened without it would declare a second, non-generic type, and the type pattern in
    /// <c>CopyPropertiesTo</c> would name that type instead.
    /// </summary>
    private static readonly SymbolDisplayFormat s_declarationNameFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private static ConfigClassModel GetTargetModel(GeneratorSyntaxContext context)
    {
        ClassDeclarationSyntax classDecl = (ClassDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
        {
            return default;
        }

        // Every part of a partial class that has a base list reaches here. Build the model from the first such part
        // only: a second, identical model would add the same hint name again, which throws and discards everything
        // this generator produced for the compilation.
        SyntaxReference firstPartWithBaseList = symbol.DeclaringSyntaxReferences
            .First(static r => ((ClassDeclarationSyntax)r.GetSyntax()).BaseList != null);
        if (!classDecl.GetLocation().Equals(Location.Create(firstPartWithBaseList.SyntaxTree, firstPartWithBaseList.Span)))
        {
            return default;
        }

        bool isConfigLoader = false;
        INamedTypeSymbol? baseType = symbol.BaseType;
        while (baseType != null)
        {
            if (baseType.Name == KnownNames.ConfigurationLoader &&
                baseType.ContainingNamespace.ToString() == KnownNames.ConfigurationBindingNamespace)
            {
                isConfigLoader = true;
                break;
            }
            baseType = baseType.BaseType;
        }

        if (!isConfigLoader)
        {
            return default;
        }

        // The global namespace displays as "<global namespace>", which is not a declarable name.
        string ns = symbol.ContainingNamespace.IsGlobalNamespace ? "" : symbol.ContainingNamespace.ToString();
        string name = symbol.ToDisplayString(s_declarationNameFormat);
        string hintName = symbol.ToDisplayString().Replace(".", "_").Replace("<", "_").Replace(">", "_");

        // A type with no typed reader falls back to GetString, whose value is assigned to the property. When a string
        // cannot be assigned to it (int?, Uri, string[] ...), that emitted CS0029 in the generated file and broke the
        // build, although NALIX023 only warns and says such a property is not bound; leave it out instead.
        INamedTypeSymbol stringType = context.SemanticModel.Compilation.GetSpecialType(SpecialType.System_String);
        List<IPropertySymbol> props = [.. symbol.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(IsBindableProperty)
            .Where(p => GetIniMethod(p.Type) != "GetString"
                || context.SemanticModel.Compilation.ClassifyCommonConversion(stringType, p.Type).IsImplicit)];

        // Section comment from [IniComment] on the class
        AttributeData? sectionCommentAttr = symbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.Name is KnownNames.IniCommentAttribute or KnownNames.IniCommentShort);
        string? sectionComment = sectionCommentAttr?.ConstructorArguments.FirstOrDefault().Value?.ToString();

        // Build nesting chain (outermost first)
        List<INamedTypeSymbol> nestingChain = new();
        INamedTypeSymbol current = symbol.ContainingType;
        while (current != null)
        {
            nestingChain.Insert(0, current);
            current = current.ContainingType;
        }

        ImmutableArray<string>.Builder nestingOpeners = ImmutableArray.CreateBuilder<string>();
        foreach (INamedTypeSymbol container in nestingChain)
        {
            nestingOpeners.Add(PartialTypeDeclaration.GetOpener(container));
        }

        ImmutableArray<ConfigPropertyModel>.Builder propModels = ImmutableArray.CreateBuilder<ConfigPropertyModel>();
        foreach (IPropertySymbol p in props)
        {
            string propName = p.Name;
            string member = SerializationMember.AccessName(p);
            string method = GetIniMethod(p.Type);
            bool isString = p.Type.SpecialType == SpecialType.System_String;
            bool isEnum = p.Type.TypeKind == TypeKind.Enum;

            // Property comment
            AttributeData? commentAttr = p.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.Name is KnownNames.IniCommentAttribute or KnownNames.IniCommentShort);
            string? comment = commentAttr?.ConstructorArguments.FirstOrDefault().Value?.ToString();

            ImmutableArray<string>.Builder validationSnippets = ImmutableArray.CreateBuilder<string>();
            foreach (AttributeData attr in p.GetAttributes())
            {
                string attrName = attr.AttributeClass?.Name ?? "";
                string attrNs = attr.AttributeClass?.ContainingNamespace.ToString() ?? "";

                if (attrName == KnownNames.ValueRangeAttributeName && attrNs == KnownNames.ValidationNamespace)
                {
                    // [ValueRange(min, max)] — double or long constructor args
                    bool useInt64 = false;
                    foreach (KeyValuePair<string, TypedConstant> na in attr.NamedArguments)
                    {
                        if (na.Key == "UseInt64" && na.Value.Value is true) { useInt64 = true; break; }
                    }

                    string minVal, maxVal, minStr, maxStr;
                    string value = $"this.{member}";
                    if (useInt64)
                    {
                        long lo = 0, hi = 0;
                        foreach (KeyValuePair<string, TypedConstant> na in attr.NamedArguments)
                        {
                            if (na.Key == "MinimumInt64" && na.Value.Value is long lv)
                            {
                                lo = lv;
                            }
                            else if (na.Key == "MaximumInt64" && na.Value.Value is long hv)
                            {
                                hi = hv;
                            }
                        }
                        foreach (TypedConstant ca in attr.ConstructorArguments)
                        {
                            if (ca.Value is long lv)
                            {
                                if (lo == 0 && lv != 0)
                                {
                                    lo = lv;
                                }
                                else
                                {
                                    hi = lv;
                                }
                            }
                        }
                        minStr = lo.ToString(CultureInfo.InvariantCulture);
                        maxStr = hi.ToString(CultureInfo.InvariantCulture);
                        string loLit = lo switch { int.MaxValue => "global::System.Int32.MaxValue", long.MaxValue => "global::System.Int64.MaxValue", _ => lo.ToString(CultureInfo.InvariantCulture) };
                        string hiLit = hi switch { int.MaxValue => "global::System.Int32.MaxValue", long.MaxValue => "global::System.Int64.MaxValue", _ => hi.ToString(CultureInfo.InvariantCulture) };
                        minVal = loLit;
                        maxVal = hiLit;
                    }
                    else
                    {
                        minStr = FormatConstant(attr.ConstructorArguments[0].Value);
                        maxStr = FormatConstant(attr.ConstructorArguments[1].Value);
                        minVal = minStr;
                        maxVal = maxStr;
                        if (attr.ConstructorArguments[0].Value is double minDouble)
                        {
                            minVal = FormatDoubleBound(minDouble);
                            maxVal = FormatDoubleBound((double)attr.ConstructorArguments[1].Value!);
                            value = DoubleComparand(p, member);
                        }
                    }

                    validationSnippets.Add($"if ({value} < {minVal} || {value} > {maxVal}) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} must be between {minStr} and {maxStr}.\");");
                }
                else if (attrName == KnownNames.DurationRangeAttributeName && attrNs == KnownNames.ValidationNamespace)
                {
                    // [DurationRange("00:00:01", "1.00:00:00")] — string TimeSpan args
                    string minStr = attr.ConstructorArguments[0].Value?.ToString() ?? "00:00:00";
                    string maxStr = attr.ConstructorArguments[1].Value?.ToString() ?? "00:00:00";
                    validationSnippets.Add($"if (this.{member} < global::System.TimeSpan.Parse(\"{minStr}\") || this.{member} > global::System.TimeSpan.Parse(\"{maxStr}\")) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} must be between {minStr} and {maxStr}.\");");
                }
                else if (attrName == KnownNames.LengthAttributeName && attrNs == KnownNames.ValidationNamespace)
                {
                    // [Length(n)] — minimum length for string / collection
                    string minLen = FormatConstant(attr.ConstructorArguments[0].Value);
                    if (p.Type.SpecialType == SpecialType.System_String || p.Type is IArrayTypeSymbol)
                    {
                        validationSnippets.Add($"if (this.{member} is not null && this.{member}.Length < {minLen}) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} length must be at least {minLen}.\");");
                    }
                    else
                    {
                        // ICollection<T> / IReadOnlyCollection<T> — try .Count
                        validationSnippets.Add($"if (this.{member} is not null && this.{member}.Count < {minLen}) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} count must be at least {minLen}.\");");
                    }
                }
                else if (attrName == "RangeAttribute" && attrNs is "System.ComponentModel.DataAnnotations")
                {
                    // Legacy DataAnnotations RangeAttribute — kept for backward compatibility
                    string minVal = "", maxVal = "", minStr = "", maxStr = "";
                    string value = $"this.{member}";
                    if (attr.ConstructorArguments.Length >= 3 || (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Kind == TypedConstantKind.Type))
                    {
                        minStr = FormatConstant(attr.ConstructorArguments[1].Value);
                        maxStr = FormatConstant(attr.ConstructorArguments[2].Value);
                        minVal = minStr;
                        maxVal = maxStr;

                        if (attr.ConstructorArguments[0].Value is ITypeSymbol ts)
                        {
                            if (ts.SpecialType == SpecialType.System_Double) { minVal += "d"; maxVal += "d"; }
                            else if (ts.SpecialType == SpecialType.System_Single) { minVal += "f"; maxVal += "f"; }
                            else if (ts.SpecialType == SpecialType.System_Decimal) { minVal += "m"; maxVal += "m"; }
                            else if (ts.Name == "TimeSpan")
                            {
                                minVal = $"global::System.TimeSpan.Parse(\"{minStr}\")";
                                maxVal = $"global::System.TimeSpan.Parse(\"{maxStr}\")";
                            }
                        }
                    }
                    else if (attr.ConstructorArguments.Length >= 2)
                    {
                        minStr = FormatConstant(attr.ConstructorArguments[0].Value);
                        maxStr = FormatConstant(attr.ConstructorArguments[1].Value);
                        minVal = minStr;
                        maxVal = maxStr;

                        if (attr.ConstructorArguments[0].Value is double minDouble)
                        {
                            minVal = FormatDoubleBound(minDouble);
                            maxVal = FormatDoubleBound((double)attr.ConstructorArguments[1].Value!);
                            value = DoubleComparand(p, member);
                        }
                        else if (attr.ConstructorArguments[0].Value is float) { minVal += "f"; maxVal += "f"; }
                    }

                    validationSnippets.Add($"if ({value} < {minVal} || {value} > {maxVal}) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} must be between {minStr} and {maxStr}.\");");
                }
                else if ((attrName == "RequiredAttribute" && attrNs is "System.ComponentModel.DataAnnotations") || (attrName == KnownNames.RequiredAttributeName && attrNs == KnownNames.ValidationNamespace))
                {
                    // Legacy DataAnnotations RequiredAttribute — kept for backward compatibility
                    if (!p.Type.IsValueType || p.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                    {
                        validationSnippets.Add($"if (this.{member} == null) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} is required.\");");
                    }
                }
                else if (attrName == KnownNames.AllowedEnumAttributeName && attrNs == KnownNames.ValidationNamespace)
                {
                    // [Required] — Nalix AOT-safe required check
                    if (p.Type.TypeKind == TypeKind.Enum)
                    {
                        string enumType = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        validationSnippets.Add($"if (!global::System.Enum.IsDefined(typeof({enumType}), this.{member})) throw new global::Nalix.Abstractions.Exceptions.ValidationException(\"{p.Name} is not a valid {p.Type.ToDisplayString()} value.\");");
                    }
                }
            }

            propModels.Add(new ConfigPropertyModel(propName, method, comment, isString, isEnum, validationSnippets.ToImmutable()));
        }

        // A reload binds into the live instance, so a key removed from the file must go back to the declared default,
        // not keep (and write back) the value it had. The default is read from a fresh instance when one can be built.
        bool constructible = !symbol.IsAbstract
            && !symbol.IsGenericType
            && symbol.InstanceConstructors.Any(static c => c.Parameters.Length == 0);
        string? defaultsType = constructible ? symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : null;

        return new ConfigClassModel(hintName, ns, name, sectionComment, nestingOpeners.ToImmutable(), propModels.ToImmutable(), defaultsType);
    }

    private static bool IsBindableProperty(IPropertySymbol p)
    {
        // Only instance properties hold a section's values. A static property cannot be reached through `this.` or
        // `t.` (CS0176), and an indexer has no name to emit or key to read.
        if (p.IsStatic || p.IsIndexer)
        {
            return false;
        }

        if (p.GetMethod == null || p.SetMethod == null)
        {
            return false;
        }

        // An init-only setter cannot be assigned after construction (CS8852), and an explicit interface
        // implementation ("IFoo.Bar") has no name to reach through `this.` or `t.`.
        if (p.SetMethod.IsInitOnly || !p.CanBeReferencedByName)
        {
            return false;
        }

        // Only a public property with a public setter is bound, as NALIX024 tells the user: a property kept out of
        // reach of callers must not be read from the file or written into it.
        if (p.DeclaredAccessibility != Accessibility.Public || p.SetMethod.DeclaredAccessibility != Accessibility.Public)
        {
            return false;
        }

        if (p.GetAttributes().Any(a => a.AttributeClass?.Name == KnownNames.ConfiguredIgnoreAttribute))
        {
            return false;
        }

        return true;
    }

    private static void Execute(ConfigClassModel model, SourceProductionContext context)
    {
        StringBuilder sb = new();
        _ = sb.AppendLine("// <auto-generated/>");
        _ = sb.AppendLine("#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member");
        _ = sb.AppendLine("#pragma warning disable CS8604 // Possible null reference argument.");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine("using System;");
        _ = sb.AppendLine($"using {KnownNames.ConfigurationBindingNamespace};");
        _ = sb.AppendLine();
        if (model.Namespace.Length > 0)
        {
            _ = sb.AppendLine($"namespace {model.Namespace};");
            _ = sb.AppendLine();
        }

        string indent = "";
        foreach (string opener in model.NestingOpeners)
        {
            _ = sb.AppendLine($"{indent}{opener}");
            _ = sb.AppendLine($"{indent}{{");
            indent += "    ";
        }

        _ = sb.AppendLine($"{indent}partial class {model.Name}");
        _ = sb.AppendLine($"{indent}{{");
        string i = indent + "    ";

        // ── CopyPropertiesTo ──
        _ = sb.AppendLine($"{i}protected override void CopyPropertiesTo(global::{KnownNames.ConfigurationBindingNamespace}.{KnownNames.ConfigurationLoader} other)");
        _ = sb.AppendLine($"{i}{{");
        // Only this class's own properties are listed here; an inherited configuration class binds, copies and
        // validates its own, so chain to it (ConfigurationLoader's versions are empty).
        _ = sb.AppendLine($"{i}    base.CopyPropertiesTo(other);");
        _ = sb.AppendLine($"{i}    if (other is {model.Name} t)");
        _ = sb.AppendLine($"{i}    {{");
        foreach (ConfigPropertyModel p in model.Properties)
        {
            string member = SerializationMember.AccessName(p.Name);
            _ = sb.AppendLine($"{i}        t.{member} = this.{member};");
        }
        _ = sb.AppendLine($"{i}    }}");
        _ = sb.AppendLine($"{i}}}");
        _ = sb.AppendLine();

        // ── BindProperties ──
        _ = sb.AppendLine($"{i}protected override void BindProperties(global::{KnownNames.ConfigurationBindingNamespace}.IniConfig configFile, string section)");
        _ = sb.AppendLine($"{i}{{");
        _ = sb.AppendLine($"{i}    base.BindProperties(configFile, section);");
        if (model.DefaultsType is not null && model.Properties.Length > 0)
        {
            // A derived class may set other defaults in its own constructor, so only an instance of exactly this type
            // takes them from a fresh one; any other keeps its current value, as before.
            _ = sb.AppendLine($"{i}    bool __resetToDefault = this.GetType() == typeof({model.DefaultsType});");
            _ = sb.AppendLine($"{i}    {model.DefaultsType}? __defaults = null;");
        }

        if (!string.IsNullOrEmpty(model.SectionComment))
        {
            _ = sb.AppendLine($"{i}    configFile.WriteComment(section, null, \"{Escape(model.SectionComment)}\");");
        }

        foreach (ConfigPropertyModel p in model.Properties)
        {
            string propName = p.Name;
            string member = SerializationMember.AccessName(propName);
            string varName = $"_v_{propName}";
            string method = p.IniMethod;

            _ = sb.AppendLine($"{i}    try");
            _ = sb.AppendLine($"{i}    {{");

            if (method == "GetString")
            {
                _ = sb.AppendLine($"{i}        var {varName} = configFile.{method}(section, \"{propName}\");");
                _ = sb.AppendLine($"{i}        if (!string.IsNullOrEmpty({varName}))");
                _ = sb.AppendLine($"{i}            this.{member} = {varName};");
                _ = sb.AppendLine($"{i}        else");
                _ = sb.AppendLine($"{i}        {{");
                EmitWriteDefault(sb, p, i + "            ", model.DefaultsType);
                _ = sb.AppendLine($"{i}        }}");
            }
            else if (method.StartsWith("GetEnum"))
            {
                _ = sb.AppendLine($"{i}        var {varName} = configFile.{method}(section, \"{propName}\");");
                _ = sb.AppendLine($"{i}        if ({varName} != null)");
                _ = sb.AppendLine($"{i}            this.{member} = {varName}.Value;");
                _ = sb.AppendLine($"{i}        else");
                _ = sb.AppendLine($"{i}        {{");
                EmitWriteDefault(sb, p, i + "            ", model.DefaultsType);
                _ = sb.AppendLine($"{i}        }}");
            }
            else
            {
                _ = sb.AppendLine($"{i}        var {varName} = configFile.{method}(section, \"{propName}\");");
                _ = sb.AppendLine($"{i}        if ({varName}.HasValue)");
                _ = sb.AppendLine($"{i}            this.{member} = {varName}.Value;");
                _ = sb.AppendLine($"{i}        else");
                _ = sb.AppendLine($"{i}        {{");
                EmitWriteDefault(sb, p, i + "            ", model.DefaultsType);
                _ = sb.AppendLine($"{i}        }}");
            }

            _ = sb.AppendLine($"{i}    }}");
            _ = sb.AppendLine($"{i}    catch (Exception ex) when (global::{KnownNames.ExceptionsAbstractionsNamespace}.ExceptionClassifier.IsNonFatal(ex))");
            _ = sb.AppendLine($"{i}    {{");
            _ = sb.AppendLine($"{i}        System.Diagnostics.Trace.TraceError($\"Configuration binding failed for section={{section}} key={propName}: {{ex.Message}}\");");
            _ = sb.AppendLine($"{i}    }}");
        }

        _ = sb.AppendLine($"{i}}}");
        _ = sb.AppendLine();

        // ── ValidateDataAnnotations ──
        _ = sb.AppendLine($"{i}/// <summary>");
        _ = sb.AppendLine($"{i}/// Auto-generated method that validates all properties marked with validation attributes.");
        _ = sb.AppendLine($"{i}/// </summary>");
        _ = sb.AppendLine($"{i}protected override void ValidateDataAnnotations()");
        _ = sb.AppendLine($"{i}{{");
        _ = sb.AppendLine($"{i}    base.ValidateDataAnnotations();");
        foreach (ConfigPropertyModel p in model.Properties)
        {
            foreach (string snippet in p.ValidationSnippets)
            {
                _ = sb.AppendLine($"{i}    {snippet}");
            }
        }
        _ = sb.AppendLine($"{i}}}");

        _ = sb.AppendLine($"{indent}}}");

        for (int n = model.NestingOpeners.Length - 1; n >= 0; n--)
        {
            string closeIndent = new(' ', n * 4);
            _ = sb.AppendLine($"{closeIndent}}}");
        }

        context.AddSource($"{model.HintName}.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitWriteDefault(StringBuilder sb, ConfigPropertyModel p, string ind, string? defaultsType)
    {
        string propName = p.Name;
        string member = SerializationMember.AccessName(propName);
        if (defaultsType is not null)
        {
            _ = sb.AppendLine($"{ind}if (__resetToDefault)");
            _ = sb.AppendLine($"{ind}    this.{member} = (__defaults ??= new {defaultsType}()).{member};");
        }

        if (p.Comment != null)
        {
            _ = sb.AppendLine($"{ind}configFile.WriteComment(section, \"{propName}\", \"{Escape(p.Comment)}\");");
        }

        // Hand the value itself to WriteValue: it formats it the way the Get* readers parse it (the invariant
        // culture, and the round-trip "O" format for dates). A value turned into text here first lost a date's
        // milliseconds and kind, so a default read back after a reload was not the default.
        string valueExpr = p.IsString
            ? $"this.{member} ?? string.Empty"
            : $"(object?)this.{member} ?? string.Empty";
        _ = sb.AppendLine($"{ind}configFile.WriteValue(section, \"{propName}\", {valueExpr});");
    }

    /// <summary>
    /// Gets the <c>IniConfig</c> reader for <paramref name="type"/>. An enum is written fully qualified: the generated
    /// file reopens the class in its own namespace, where a partly qualified name such as <c>Lobby.Settings.Mode</c>
    /// can bind to a type or namespace that shadows its first part (a class <c>Lobby.Lobby</c>, say).
    /// </summary>
    private static string GetIniMethod(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return $"GetEnum<{type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>";
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable &&
            nullable.TypeArguments[0].TypeKind == TypeKind.Enum)
        {
            return $"GetEnum<{nullable.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>";
        }

        return type.SpecialType switch
        {
            SpecialType.System_Boolean => "GetBool",
            SpecialType.System_Char => "GetChar",
            SpecialType.System_SByte => "GetSByte",
            SpecialType.System_Byte => "GetByte",
            SpecialType.System_Int16 => "GetInt16",
            SpecialType.System_UInt16 => "GetUInt16",
            SpecialType.System_Int32 => "GetInt32",
            SpecialType.System_UInt32 => "GetUInt32",
            SpecialType.System_Int64 => "GetInt64",
            SpecialType.System_UInt64 => "GetUInt64",
            SpecialType.System_Single => "GetSingle",
            SpecialType.System_Double => "GetDouble",
            SpecialType.System_Decimal => "GetDecimal",
            SpecialType.System_DateTime => "GetDateTime",
            SpecialType.System_String => "GetString",
            // Matched by full name: an own type called TimeSpan or Guid has no reader, and GetTimeSpan or GetGuid
            // returns a value that cannot be assigned to it (CS0029).
            SpecialType.None or _ => type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) switch
            {
                "global::System.TimeSpan" => "GetTimeSpan",
                "global::System.Guid" => "GetGuid",
                _ => "GetString"
            }
        };
    }

    /// <summary>
    /// Formats an attribute constant as a C# numeric literal body. The compiler runs generators under the
    /// developer's culture, where <see cref="object.ToString"/> can write <c>0,5</c> or a Unicode minus sign.
    /// </summary>
    private static string FormatConstant(object? value) => value switch
    {
        null => "0",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "0",
    };

    /// <summary>
    /// Writes a <see cref="double"/> range bound as a C# expression. <see cref="FormatConstant"/> writes an infinite or
    /// NaN bound as <c>Infinity</c>, <c>-Infinity</c> or <c>NaN</c>, which with a <c>d</c> suffix is not a literal.
    /// </summary>
    private static string FormatDoubleBound(double bound) => bound switch
    {
        double.PositiveInfinity => "global::System.Double.PositiveInfinity",
        double.NegativeInfinity => "global::System.Double.NegativeInfinity",
        double.NaN => "global::System.Double.NaN",
        _ => FormatConstant(bound) + "d",
    };

    /// <summary>
    /// The property value as compared with <see cref="double"/> bounds: <c>decimal</c> has no comparison operator with
    /// <c>double</c> (CS0019), so a decimal property is converted, every other numeric type already widens to it.
    /// </summary>
    private static string DoubleComparand(IPropertySymbol p, string member)
        => p.Type.SpecialType == SpecialType.System_Decimal ? $"(double)this.{member}" : $"this.{member}";

    private static string Escape(string? s) =>
        s?.Replace("\\", "\\\\")
          .Replace("\"", "\\\"")
          .Replace("\n", "\\n")
          .Replace("\r", "\\r") ?? string.Empty;
}
