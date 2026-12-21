// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Framework.Injection.DI;

namespace Nalix.Framework;

/// <summary>
/// A thread-safe, multi-purpose registry that maps enum keys and component types to reportable diagnostic instances.
/// </summary>
public sealed class ReportRegistry : SingletonBase<ReportRegistry>, IReportable
{
    private readonly ConcurrentDictionary<(Enum Key, Type Type), IReportable> _registry = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ReportRegistry"/> class.
    /// </summary>
    /// <remarks>
    /// Internal visibility is required for the source-generated singleton activator.
    /// Still not publicly constructible — the class is <see langword="sealed"/>.
    /// </remarks>
    internal ReportRegistry()
    {
    }

    /// <summary>
    /// Registers a reportable instance for the specified enum key and type.
    /// </summary>
    /// <typeparam name="T">The diagnostic or component type under which to register.</typeparam>
    /// <param name="key">The enum key.</param>
    /// <param name="instance">The reportable instance.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="instance"/> is null.</exception>
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "GetInterfaces() enumerates IReportable sub-interfaces for multi-key " +
            "diagnostic registration. All IReportable implementations are preserved because " +
            "IReportable is used as a generic constraint throughout the codebase and the types " +
            "are registered via source-generated factories. This path is purely for diagnostics.")]
    public void Register<T>(Enum key, T instance) where T : class, IReportable
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(instance);

        IReportable? replaced = null;
        _ = _registry.AddOrUpdate(
            (key, typeof(T)),
            static (_, added) => added,
            (_, previous, added) =>
            {
                replaced = previous;
                return added;
            },
            (IReportable)instance);

        // The instance this registration replaces also left aliases under its own concrete type and interfaces.
        // Drop the ones that still point at it, or Get<ItsType>, Unregister and the report keep the old instance.
        if (replaced is not null && !ReferenceEquals(replaced, instance))
        {
            this.REMOVE_ALIASES(key, replaced);
        }

        Type concreteType = instance.GetType();
        _registry[(key, concreteType)] = instance;

        foreach (Type iface in concreteType.GetInterfaces())
        {
            if (typeof(IReportable).IsAssignableFrom(iface))
            {
                _registry[(key, iface)] = instance;
            }
        }
    }

    /// <summary>
    /// Retrieves a registered reportable instance by its enum key and type.
    /// </summary>
    /// <typeparam name="T">The registered diagnostic or component type.</typeparam>
    /// <param name="key">The enum key used during registration.</param>
    /// <returns>The registered instance, or null if not found.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    public T? Get<T>(Enum key) where T : class, IReportable
    {
        ArgumentNullException.ThrowIfNull(key);

        return _registry.TryGetValue((key, typeof(T)), out IReportable? val) ? val as T : null;
    }

    /// <summary>
    /// Unregisters the instance associated with the specified enum key and type.
    /// </summary>
    /// <typeparam name="T">The diagnostic or component type.</typeparam>
    /// <param name="key">The enum key.</param>
    /// <returns>True if the instance was found and removed; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "GetInterfaces() enumerates IReportable sub-interfaces for multi-key " +
            "diagnostic unregistration. Same reasoning as Register — IReportable sub-interfaces " +
            "are preserved through generic constraints and source-generated factories.")]
    public bool Unregister<T>(Enum key) where T : class, IReportable
    {
        ArgumentNullException.ThrowIfNull(key);

        bool removed = _registry.TryRemove((key, typeof(T)), out IReportable? instance);
        if (instance is not null)
        {
            this.REMOVE_ALIASES(key, instance);
        }

        return removed;
    }

    /// <summary>
    /// Removes the concrete-type and interface aliases of <paramref name="instance"/> under <paramref name="key"/>
    /// that still point at it. Another instance registered under the same key may own some of them (for example,
    /// the last registration owns the shared IReportable slot).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Same reasoning as Register: IReportable sub-interfaces are preserved through generic " +
            "constraints and source-generated factories. This path is purely for diagnostics.")]
    private void REMOVE_ALIASES(Enum key, IReportable instance)
    {
        Type concreteType = instance.GetType();
        _ = _registry.TryRemove(new KeyValuePair<(Enum Key, Type Type), IReportable>((key, concreteType), instance));

        foreach (Type iface in concreteType.GetInterfaces())
        {
            if (typeof(IReportable).IsAssignableFrom(iface))
            {
                _ = _registry.TryRemove(new KeyValuePair<(Enum Key, Type Type), IReportable>((key, iface), instance));
            }
        }
    }

    /// <summary>
    /// Clears all registrations in the registry.
    /// </summary>
    public void Clear() => _registry.Clear();

    /// <inheritdoc />
    protected override void DisposeManaged() => this.Clear();

    /// <inheritdoc />
    public void WriteReportData(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        HashSet<SeenRegistration> seen = [];
        writer.WriteStartObject();
        writer.WriteStartArray("Registrations");

        foreach (KeyValuePair<(Enum Key, Type Type), IReportable> pair in _registry)
        {
            Type concreteType = pair.Value.GetType();
            if (pair.Key.Type != concreteType && _registry.ContainsKey((pair.Key.Key, concreteType)))
            {
                continue;
            }

            if (!seen.Add(new SeenRegistration(pair.Key.Key, pair.Value)))
            {
                continue;
            }

            writer.WriteStartObject();

            Type keyType = pair.Key.Key.GetType();
            writer.WriteString("KeyType", keyType.FullName ?? keyType.Name);
            writer.WriteString("KeyValue", pair.Key.Key.ToString());
            writer.WriteString("TargetType", pair.Key.Type.FullName ?? pair.Key.Type.Name);

            writer.WritePropertyName("Data");
            pair.Value.WriteReportData(writer);

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Writes report data for all registered instances of type <typeparamref name="T"/> to the specified JSON writer.
    /// </summary>
    /// <typeparam name="T">The type of reportable instances to include.</typeparam>
    /// <param name="writer">The JSON writer to write to.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is null.</exception>
    public void WriteReportData<T>(Utf8JsonWriter writer) where T : class, IReportable
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteStartArray("Registrations");

        foreach (KeyValuePair<(Enum Key, Type Type), IReportable> pair in _registry)
        {
            if (pair.Key.Type == typeof(T))
            {
                writer.WriteStartObject();

                Type keyType = pair.Key.Key.GetType();
                writer.WriteString("KeyType", keyType.FullName ?? keyType.Name);
                writer.WriteString("KeyValue", pair.Key.Key.ToString());
                writer.WriteString("TargetType", pair.Key.Type.FullName ?? pair.Key.Type.Name);

                writer.WritePropertyName("Data");
                pair.Value.WriteReportData(writer);

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <inheritdoc />
    public string GenerateReport()
    {
        StringBuilder sb = new();
        HashSet<SeenRegistration> seen = [];
        _ = sb.AppendLine("Report Registry Status:");
        _ = sb.AppendLine("-----------------------");
        foreach (KeyValuePair<(Enum Key, Type Type), IReportable> pair in _registry)
        {
            Type concreteType = pair.Value.GetType();
            if (pair.Key.Type != concreteType && _registry.ContainsKey((pair.Key.Key, concreteType)))
            {
                continue;
            }

            if (!seen.Add(new SeenRegistration(pair.Key.Key, pair.Value)))
            {
                continue;
            }

            _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"- Key: [{pair.Key.Key.GetType().Name}.{pair.Key.Key}] Type: {pair.Key.Type.Name} -> Instance: {concreteType.Name}");
        }
        return sb.ToString();
    }

    private readonly struct SeenRegistration(Enum key, IReportable instance) : IEquatable<SeenRegistration>
    {
        private readonly Enum _key = key;
        private readonly IReportable _instance = instance;

        public bool Equals(SeenRegistration other)
            => _key.Equals(other._key) && ReferenceEquals(_instance, other._instance);

        public override bool Equals(object? obj) => obj is SeenRegistration other && this.Equals(other);

        public override int GetHashCode() => HashCode.Combine(_key, RuntimeHelpers.GetHashCode(_instance));
    }
}
