// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Framework.Injection.DI;
using Xunit;

namespace Nalix.Framework.Tests.Injection.DI;

public sealed class SingletonTests : IDisposable
{
    public SingletonTests() => Singleton.Clear();

    public void Dispose() => Singleton.Clear();

    [Fact]
    public void Resolve_WhenInstanceRegistered_ReturnsSameInstance()
    {
        Service service = new("alpha");

        Singleton.Register<Service>(service);
        Service? resolved = Singleton.Resolve<Service>();

        Assert.Same(service, resolved);
        Assert.True(Singleton.IsRegistered<Service>());
    }

    [Fact]
    public void Register_WhenDuplicateWithoutOverwrite_ThrowsInvalidOperationException()
    {
        Singleton.Register<Service>(new Service("a"));

        Assert.Throws<InvalidOperationException>(() => Singleton.Register<Service>(new Service("b")));
    }

    [Fact]
    public void Register_WhenOverwriteAllowed_ReplacesResolvedService()
    {
        Singleton.Register<Service>(new Service("old"));
        Singleton.Register<Service>(new Service("new"), allowOverwrite: true);

        Service? resolved = Singleton.Resolve<Service>();

        Assert.NotNull(resolved);
        Assert.Equal("new", resolved!.Name);
    }

    [Fact]
    public void Resolve_WhenInterfaceRegisteredWithFactory_ReturnsFactoryInstance()
    {
        Singleton.Register<IService, Service>(() => new Service("factory"));

        IService? resolved = Singleton.Resolve<IService>();

        Assert.NotNull(resolved);
        Assert.Equal("factory", resolved!.Name);
    }

    [Fact]
    public void Resolve_WhenFactoryRegisteredAndCreateDisabled_DoesNotRunFactory()
    {
        int created = 0;
        Singleton.Register<IService, Service>(() =>
        {
            created++;
            return new Service("factory");
        });

        IService? peeked = Singleton.Resolve<IService>(createIfNotExists: false);

        Assert.Null(peeked);
        Assert.Equal(0, created);

        IService? resolved = Singleton.Resolve<IService>();
        Assert.Equal("factory", resolved!.Name);
        Assert.Same(resolved, Singleton.Resolve<IService>(createIfNotExists: false));
        Assert.Equal(1, created);
    }

    [Fact]
    public void Resolve_WhenFactoryCreatesDefaultImplementation_ReturnsImplementation()
    {
        Singleton.Register<IService, DefaultService>(() => new DefaultService());

        IService? resolved = Singleton.Resolve<IService>();

        Assert.NotNull(resolved);
        Assert.Equal("default", resolved!.Name);
    }

    [Fact]
    public void Resolve_WhenInterfaceRegisteredWithoutFactoryOrActivator_ThrowsInvalidOperationException()
    {
        Singleton.Register<IService, DefaultService>();

        // Must fail fast - no generated activator exists for DefaultService
        // (it is a private nested test class, not [Injectable] or SingletonBase<T>).
        Assert.Throws<InvalidOperationException>(() => Singleton.Resolve<IService>());
    }

    [Fact]
    public void Resolve_WhenNotRegisteredAndCreateDisabled_ReturnsNull()
    {
        Service? resolved = Singleton.Resolve<Service>(createIfNotExists: false);

        Assert.Null(resolved);
    }

    [Fact]
    public void Resolve_WhenNotRegisteredAndCreateEnabled_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => Singleton.Resolve<Service>(createIfNotExists: true));
    }

    [Fact]
    public void Remove_WhenTypeRegistered_UnregistersType()
    {
        Singleton.Register<Service>(new Service("x"));
        Assert.True(Singleton.IsRegistered<Service>());

        Singleton.Remove<Service>();

        Assert.False(Singleton.IsRegistered<Service>());
        Assert.Null(Singleton.Resolve<Service>(createIfNotExists: false));
    }

    [Fact]
    public void Dispose_WhenServicesWereResolved_DisposesCreatedServices()
    {
        DisposableService disposable = new();
        Singleton.Register<DisposableService>(disposable);
        _ = Singleton.Resolve<DisposableService>();

        Singleton.Dispose();

        Assert.True(disposable.IsDisposed);
        Assert.False(Singleton.IsDisposing);
    }

    [Fact]
    public void Clear_AfterInterfaceResolvedToRegisteredImplementation_ForgetsInterface()
    {
        Service service = new("alpha");
        Singleton.Register<IService, Service>();
        Singleton.Register<Service>(service);
        Assert.Same(service, Singleton.Resolve<IService>());

        Singleton.Clear();

        Assert.Null(Singleton.Resolve<IService>(createIfNotExists: false));
    }

    [Fact]
    public void Register_WhenImplementationOverwritten_InterfaceResolvesNewInstance()
    {
        Singleton.Register<IService, Service>();
        Singleton.Register<Service>(new Service("old"));
        Assert.Equal("old", Singleton.Resolve<IService>()!.Name);

        Singleton.Register<Service>(new Service("new"), allowOverwrite: true);

        Assert.Equal("new", Singleton.Resolve<IService>()!.Name);
    }

    [Fact]
    public void Remove_WhenImplementationRemoved_InterfaceNoLongerResolvesIt()
    {
        Singleton.Register<IService, Service>();
        Singleton.Register<Service>(new Service("alpha"));
        _ = Singleton.Resolve<IService>();

        Singleton.Remove<Service>();

        Assert.Null(Singleton.Resolve<IService>(createIfNotExists: false));
    }

    [Fact]
    public void Register_WhenActivatedImplementationOverwritten_InterfaceResolvesNewInstance()
    {
        SingletonActivatorCache.Register(typeof(ActivatedService), static () => new ActivatedService("activated"));
        Singleton.Register<IService, ActivatedService>();
        Assert.Equal("activated", Singleton.Resolve<IService>()!.Name);

        ActivatedService replacement = new("new");
        Singleton.Register<ActivatedService>(replacement, allowOverwrite: true);

        Assert.Same(replacement, Singleton.Resolve<ActivatedService>());
        Assert.Same(replacement, Singleton.Resolve<IService>());
    }

    [Fact]
    public void Remove_WhenActivatedImplementationRemoved_InterfaceNoLongerResolvesIt()
    {
        SingletonActivatorCache.Register(typeof(ActivatedService), static () => new ActivatedService("activated"));
        Singleton.Register<IService, ActivatedService>();
        _ = Singleton.Resolve<IService>();

        Singleton.Remove<ActivatedService>();

        Assert.Null(Singleton.Resolve<IService>(createIfNotExists: false));
    }

    [Fact]
    public void Dispose_WhenInstanceRegisteredUnderTwoTypes_DisposesItOnce()
    {
        CountingDisposable disposable = new();
        Singleton.Register<CountingDisposable>(disposable);
        Singleton.Register<IDisposable>(disposable);
        _ = Singleton.Resolve<CountingDisposable>();
        _ = Singleton.Resolve<IDisposable>();

        Singleton.Dispose();

        Assert.Equal(1, disposable.DisposeCount);
    }

    private interface IService
    {
        string Name { get; }
    }

    private sealed class Service(string name) : IService
    {
        public string Name { get; } = name;
    }

    private sealed class ActivatedService(string name) : IService
    {
        public string Name { get; } = name;
    }

    private sealed class DefaultService : IService
    {
        public string Name => "default";
    }

    private sealed class DisposableService : IDisposable
    {
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class CountingDisposable : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
