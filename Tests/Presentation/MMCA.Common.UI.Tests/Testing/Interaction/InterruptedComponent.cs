using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;

namespace MMCA.Common.UI.Tests.Testing.Interaction;

/// <summary>
/// A rendered component that is interrupted at the worst moment: each time its elements are read,
/// <paramref name="interrupt"/> runs to its end on another thread before the reader gets them. A
/// re-render raised there runs at once when the renderer is free, and queues when the reader holds the
/// renderer, exactly as it does for a real timer.
/// </summary>
/// <typeparam name="TComponent">The rendered component's type.</typeparam>
/// <param name="inner">The rendered component every member reads.</param>
/// <param name="interrupt">What the other thread does.</param>
internal sealed class InterruptedComponent<TComponent>(IRenderedComponent<TComponent> inner, Action interrupt)
    : IRenderedComponent<TComponent>
    where TComponent : IComponent
{
    public event EventHandler? OnAfterRender
    {
        add => inner.OnAfterRender += value;
        remove => inner.OnAfterRender -= value;
    }

    public event EventHandler? OnMarkupUpdated
    {
        add => inner.OnMarkupUpdated += value;
        remove => inner.OnMarkupUpdated -= value;
    }

    public TComponent Instance => inner.Instance;

    public string Markup => inner.Markup;

    public bool IsDisposed => inner.IsDisposed;

    public int ComponentId => inner.ComponentId;

    public int RenderCount => inner.RenderCount;

    public IServiceProvider Services => inner.Services;

    public INodeList Nodes
    {
        get
        {
            var nodes = inner.Nodes;
            var other = new Thread(() => interrupt());
            other.Start();
            other.Join();
            return nodes;
        }
    }

    public void Dispose() => inner.Dispose();
}
