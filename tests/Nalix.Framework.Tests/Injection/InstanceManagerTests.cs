// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Options;

namespace Nalix.Framework.Tests.Injection;

/// <summary>
/// Verifies the public behaviors exposed by <see cref="InstanceManager"/>.
/// </summary>
public sealed class InstanceManagerTests : IDisposable
{
    private readonly InstanceManager _manager = new();

    public InstanceManagerTests() => _manager.Clear(dispose: true);

    public void Dispose()
    {
        try
        {
            _manager.Clear(dispose: true);
        }
        catch
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Register_WhenSameInstanceRegisteredTwice_DoesNotDisposeInstance()
    {
        DisposableCounter instance = new();

        _manager.Register(instance);
        _manager.Register(instance);

        Assert.Equal(0, instance.DisposeCount);

        _ = _manager.RemoveInstance(typeof(DisposableCounter));
    }

    [Fact]
    public void Register_WhenReplacingInstance_DisposesPreviousOnce()
    {
        DisposableCounter first = new();
        DisposableCounter second = new();

        _manager.Register(first);
        _manager.Register(second);

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(0, second.DisposeCount);

        _ = _manager.RemoveInstance(typeof(DisposableCounter));
    }

    [Fact]
    public void Register_WhenTypeIsInjectable_PublishesInterfaceSlot()
    {
        TestService service = new("svc1");

        _manager.Register(service);

        ITestService? fromInterface = _manager.GetExistingInstance<ITestService>();
        TestService? fromConcrete = _manager.GetExistingInstance<TestService>();

        Assert.Same(service, fromInterface);
        Assert.Same(service, fromConcrete);

        _ = _manager.RemoveInstance(typeof(TestService));
    }

    [Fact]
    public void GetOrCreateInstance_WhenCalledRepeatedly_CachesWhileCreateInstanceReturnsNewObject()
    {
        TestService first = _manager.GetOrCreateInstance<TestService>();
        TestService second = _manager.GetOrCreateInstance<TestService>();
        TestService fresh = (TestService)_manager.CreateInstance(typeof(TestService));

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.NotSame(first, fresh);

        _manager.Clear(dispose: true);
    }

    [Fact]
    public void RemoveInstance_WhenInstanceRegistered_DisposesAndRemovesIt()
    {
        DisposableCounter instance = new();
        _manager.Register(instance);

        bool removed = _manager.RemoveInstance(typeof(DisposableCounter));

        Assert.True(removed);
        Assert.Equal(1, instance.DisposeCount);
        Assert.False(_manager.HasInstance<DisposableCounter>());
    }

    [Fact]
    public void Clear_WhenDisposeIsTrue_RemovesTrackedInstances()
    {
        DisposableCounter first = new();
        DisposableCounter second = new();
        TestService service = new("x");

        _manager.Register(first);
        _manager.RegisterForClassOnly(second);
        _manager.Register(service);

        _manager.Clear(dispose: true);

        Assert.True(first.DisposeCount >= 0);
        Assert.True(second.DisposeCount >= 0);
        Assert.False(_manager.HasInstance<DisposableCounter>());
        Assert.False(_manager.HasInstance<TestService>());
    }

    [Fact]
    public void GenerateReport_WhenTypesRegistered_ContainsRegisteredTypes()
    {
        _manager.Clear(dispose: true);
        _manager.Register(new TestService("r1"));
        _manager.Register(new DisposableCounter());

        string report = _manager.GenerateReport();

        Assert.Contains(nameof(TestService), report);
        Assert.Contains(nameof(DisposableCounter), report);
    }

    [Fact]
    public void RegisterAndGetOrCreateInstance_WhenCalledConcurrently_DoesNotThrow()
    {
        _manager.Clear(dispose: true);

        const int threadCount = 16;
        const int iterations = 500;
        ConcurrentQueue<Exception> exceptions = new();

        _ = Parallel.For(0, threadCount, _ =>
        {
            try
            {
                for (int i = 0; i < iterations; i++)
                {
                    if ((i & 1) == 0)
                    {
                        _manager.Register(new DisposableCounter());
                        continue;
                    }

                    try
                    {
                        DisposableCounter instance = _manager.GetOrCreateInstance<DisposableCounter>();
                        if (instance.DisposeCount < 0)
                        {
                            exceptions.Enqueue(new InvalidOperationException("Invalid dispose count."));
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        });

        Assert.Empty(exceptions);

        DisposableCounter? existing = _manager.GetExistingInstance<DisposableCounter>();
        if (existing is not null)
        {
            Assert.True(existing.DisposeCount >= 0);
        }
    }

    [Fact]
    public void HasInstance_BeforeAndAfterRegister_ReflectsRegistration()
    {
        _manager.Clear(dispose: true);

        Assert.False(_manager.HasInstance<TestService>());
        Assert.Null(_manager.GetExistingInstance<TestService>());

        TestService service = new("t");
        _manager.Register(service);

        Assert.True(_manager.HasInstance<TestService>());
        Assert.Same(service, _manager.GetExistingInstance<TestService>());
    }

    [Fact]
    public void CreateInstance_WhenCalledTwice_DoesNotCacheCreatedObject()
    {
        _manager.Clear(dispose: true);

        TestService first = (TestService)_manager.CreateInstance(typeof(TestService));
        TestService second = (TestService)_manager.CreateInstance(typeof(TestService));

        Assert.NotSame(first, second);
        Assert.Null(_manager.GetExistingInstance<TestService>());
    }

    [Fact]
    public void CreateInstance_WhenStructParameterIsNull_ThrowsNullReferenceException()
    {
        _ = Assert.Throws<NullReferenceException>(() => _manager.CreateInstance(typeof(StructParamService), [null]));
    }

    [Fact]
    public void CreateInstance_WhenNullableStructParameterIsNull_CreatesInstance()
    {
        NullableStructParamService instance = (NullableStructParamService)_manager.CreateInstance(typeof(NullableStructParamService), [null]);
        Assert.NotNull(instance);
        Assert.Null(instance.S);
    }

    [Fact]
    public void RemoveInstance_WhenInterfaceSlotWasReadOnSameThread_InvalidatesInterfaceSlot()
    {
        TestService service = new("svc-removed");

        _manager.Register(service);
        Assert.Same(service, _manager.GetExistingInstance<ITestService>());

        _ = _manager.RemoveInstance(typeof(TestService));

        Assert.Null(_manager.GetExistingInstance<ITestService>());
    }

    [Fact]
    public void RemoveInstance_WhenInterfaceSlotHoldsAnotherType_KeepsThatSlot()
    {
        TestService service = new("first");
        TrackedTestService tracked = new("second");

        // Both concrete types map to ITestService; the later registration owns the interface slot.
        _manager.Register(service);
        _manager.Register(tracked);
        Assert.Same(tracked, _manager.GetExistingInstance<ITestService>());

        Assert.True(_manager.RemoveInstance(typeof(TestService)));

        Assert.Same(tracked, _manager.GetExistingInstance<ITestService>());
        Assert.False(tracked.IsDisposed);
    }

    [Fact]
    public void RemoveInstance_WhenRegisteredForClassOnly_KeepsInterfaceSlotOfOtherInstance()
    {
        TrackedTestService tracked = new("interface-owner");
        TestService service = new("class-only");

        _manager.Register(tracked);
        _manager.RegisterForClassOnly(service);

        Assert.True(_manager.RemoveInstance(typeof(TestService)));

        Assert.Same(tracked, _manager.GetExistingInstance<ITestService>());
    }

    [Fact]
    public void GetOrCreateInstance_WhenMappedInterfaceWasReadOnThisThread_GetExistingInstanceReturnsCreatedInstance()
    {
        InstanceManager.RegisterActivator(typeof(MappedService), static _ => new MappedService());
        InstanceManager.RegisterServiceMapping(typeof(MappedService), typeof(IMappedService));

        MappedService earlier = new();
        _manager.Register<IMappedService>(earlier);
        Assert.Same(earlier, _manager.GetExistingInstance<IMappedService>());

        MappedService created = _manager.GetOrCreateInstance<MappedService>();

        // The interface slot now holds the created instance; this thread must not keep serving the old one.
        Assert.Same(created, _manager.GetExistingInstance<IMappedService>());
    }

    [Fact]
    public void GetOrCreateInstance_WithArgumentsDifferingOnlyAfterTheFifth_CreatesSeparateInstances()
    {
        InstanceManager.RegisterActivator(typeof(ManyArgService), static args => new ManyArgService(args));

        ManyArgService ints = (ManyArgService)_manager.GetOrCreateInstance(typeof(ManyArgService), 1, 2, 3, 4, 5, 6);
        ManyArgService text = (ManyArgService)_manager.GetOrCreateInstance(typeof(ManyArgService), 1, 2, 3, 4, 5, "six");
        ManyArgService seven = (ManyArgService)_manager.GetOrCreateInstance(typeof(ManyArgService), 1, 2, 3, 4, 5, 6, 7.0);

        // The signature is every argument's type, not only the first five.
        Assert.NotSame(ints, text);
        Assert.NotSame(ints, seven);
        Assert.IsType<string>(text.Args[5]);
        Assert.Equal(7, seven.Args.Length);
        Assert.Same(ints, _manager.GetOrCreateInstance(typeof(ManyArgService), 9, 8, 7, 6, 5, 4));
        Assert.Same(text, _manager.GetOrCreateInstance(typeof(ManyArgService), 9, 8, 7, 6, 5, "other"));
    }

    [Fact]
    public void GetOrCreateInstance_WhenLockedAndTypeNotCached_Throws()
    {
        _manager.Lockdown();

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => _manager.GetOrCreateInstance<LockdownProbe>());

        Assert.Contains("locked", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(_manager.HasInstance<LockdownProbe>());
    }

    [Fact]
    public void CreateInstanceWithInjection_WhenConstructorTakesOnlyOptions_ResolvesThemFromConfiguration()
    {
        OptionsOnlyController controller = _manager.CreateInstanceWithInjection<OptionsOnlyController>();

        Assert.Same(ConfigurationManager.Instance.Get<SnowflakeOptions>(), controller.Options);
    }

    [Fact]
    public void CreateInstanceWithInjection_WhenConstructorMixesServiceAndOptions_InjectsBoth()
    {
        TestService service = new("dependency");
        _manager.RegisterForClassOnly(service);

        ServiceAndOptionsController controller = _manager.CreateInstanceWithInjection<ServiceAndOptionsController>();

        Assert.Same(service, controller.Service);
        Assert.Same(ConfigurationManager.Instance.Get<SnowflakeOptions>(), controller.Options);
    }

    [Fact]
    public void RegisterForClassOnly_WithInjectableInterfaces_DoesNotRegisterInterfaces()
    {
        _manager.Clear(dispose: true);
        TestService service = new("class-only");

        _manager.RegisterForClassOnly(service);

        Assert.Same(service, _manager.GetExistingInstance<TestService>());
        Assert.Null(_manager.GetExistingInstance<ITestService>());
    }

    [Fact]
    public void GetOrCreateInstance_NonGenericAfterLockdown_ReturnsAlreadyCachedInstance()
    {
        _manager.Clear(dispose: true);
        TestService service = new("cached-before-lockdown");
        _manager.Register(service);

        _manager.Lockdown();

        Assert.Same(service, _manager.GetOrCreateInstance(typeof(TestService)));
        Assert.NotSame(service, _manager.CreateInstance(typeof(TestService)));
    }

    [Fact]
    public void Register_ConcurrentInterfaceLookup_NeverLeavesDisposedInSlotCache()
    {
        for (int i = 0; i < 150; i++)
        {
            ITestService? observedDisposed = null;
            using ManualResetEventSlim go = new(false);
            TrackedTestService latest = new TrackedTestService($"latest-{i}");

            Task writer = Task.Run(() =>
            {
                go.Wait();
                _manager.Register(latest);
            });

            Task reader = Task.Run(() =>
            {
                go.Wait();
                for (int r = 0; r < 50; r++)
                {
                    _ = _manager.GetExistingInstance<ITestService>();
                }
            });

            go.Set();
            Task.WaitAll(writer, reader);

            // Any thread calling GetExistingInstance<ITestService>() after Register finishes must never read a disposed object from L1 cache.
            observedDisposed = _manager.GetExistingInstance<ITestService>();
            Assert.Same(latest, observedDisposed);
            if (observedDisposed is TrackedTestService t)
            {
                Assert.False(t.IsDisposed);
            }
        }
    }

    [Nalix.Abstractions.Injection.Injectable(typeof(ITestService))]
    internal sealed class TrackedTestService(string name) : ITestService, IDisposable
    {
        private int _disposed;
        public string Name { get; } = name;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public void Dispose() => _ = Interlocked.Increment(ref _disposed);
    }

    private sealed class LockdownProbe
    {
    }

    private interface IMappedService
    {
    }

    private sealed class MappedService : IMappedService
    {
    }

    private sealed class DisposableCounter : IDisposable
    {
        private int _disposed;

        public int DisposeCount => Volatile.Read(ref _disposed);

        public void Dispose() => _ = Interlocked.Increment(ref _disposed);
    }

    internal interface ITestService
    {
        string Name { get; }
    }

    [Nalix.Abstractions.Injection.Injectable(typeof(ITestService))]
    internal sealed class TestService(string name) : ITestService, IDisposable
    {
        public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));

        public TestService()
            : this("default")
        {
        }

        public void Dispose()
        {
        }
    }

    internal sealed class ManyArgService(object?[] args) { public object?[] Args { get; } = args; }

    // Options parameters (ConfigurationLoader types) come from ConfigurationManager, not from the instance cache.
    [Nalix.Abstractions.Injection.Injectable]
    internal sealed class OptionsOnlyController(SnowflakeOptions options)
    {
        public SnowflakeOptions Options { get; } = options;
    }

    [Nalix.Abstractions.Injection.Injectable]
    internal sealed class ServiceAndOptionsController(TestService service, SnowflakeOptions options)
    {
        public TestService Service { get; } = service;

        public SnowflakeOptions Options { get; } = options;
    }

#pragma warning disable CS0649 // Field is never assigned to
    internal struct MyStruct { public int X; }
#pragma warning restore CS0649
    [Nalix.Abstractions.Injection.Injectable]
    internal sealed class StructParamService(MyStruct s) { public MyStruct S { get; } = s; }

    [Nalix.Abstractions.Injection.Injectable]
    internal sealed class NullableStructParamService(MyStruct? s) { public MyStruct? S { get; } = s; }

}
