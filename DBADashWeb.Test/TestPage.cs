using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.ExceptionServices;

#pragma warning disable BL0006 // There is no other way to read what a component draws without adding a library for it

namespace DBADashWeb.Test;

/// <summary>A page without a browser, for what happens when someone types and clicks in it</summary>
internal sealed class TestPage(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
{
    private int root;
    private Exception? error;

    public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

    /// <param name="Text">With the text of what is in it</param>
    public sealed record Element(string Name, IReadOnlyDictionary<string, object?> Attributes, IReadOnlyDictionary<string, ulong> Events, string Text);

    public static async Task<TestPage> OpenAsync<T>(Action<IServiceCollection> configure) where T : IComponent
    {
        var services = new ServiceCollection().AddLogging();
        configure(services);
        var page = new TestPage(services.BuildServiceProvider());
        await page.Dispatcher.InvokeAsync(() =>
        {
            page.root = page.AssignRootComponentId(page.InstantiateComponent(typeof(T)));
            return page.RenderRootComponentAsync(page.root);
        });
        page.ThrowIfFailed();
        return page;
    }

    public IReadOnlyList<Element> Elements()
    {
        var found = new List<Element>();
        Add(root, found);
        return found;
    }

    public Element Single(string name, string? text = null) => Elements().Single(e => e.Name == name && (text == null || e.Text.Trim() == text));

    /// <summary>The box in a label that starts with some text</summary>
    public Task TypeAsync(string label, string value, int which = 0)
    {
        var elements = Elements();
        var labels = elements.Select((e, i) => (e, i)).Where(l => l.e.Name == "label" && l.e.Text.Trim().StartsWith(label, StringComparison.Ordinal)).ToList();
        if (labels.Count <= which) throw new InvalidOperationException($"There is no {label} box {which}: {string.Join(" | ", elements.Where(e => e.Name is "label" or "select" or "input").Select(e => $"{e.Name} {e.Text.Trim()}"))}");
        return SendAsync(elements.Skip(labels[which].i).First(e => e.Name is "input" or "select"), "onchange", new ChangeEventArgs { Value = value });
    }

    public Task ClickAsync(string button) => SendAsync(Single("button", button), "onclick", new MouseEventArgs());

    public async Task SendAsync(Element element, string name, EventArgs args)
    {
        await Dispatcher.InvokeAsync(() => DispatchEventAsync(element.Events[name], null, args));
        ThrowIfFailed();
    }

    private string Add(int component, List<Element> found)
    {
        var frames = GetCurrentRenderTreeFrames(component);
        return Add(frames.Array, 0, frames.Count, found);
    }

    private string Add(RenderTreeFrame[] frames, int from, int to, List<Element> found)
    {
        var text = string.Empty;
        for (var i = from; i < to; i++)
        {
            ref var frame = ref frames[i];
            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Text:
                    text += frame.TextContent;
                    break;
                case RenderTreeFrameType.Markup:
                    text += System.Text.RegularExpressions.Regex.Replace(frame.MarkupContent, "<[^>]*>", string.Empty);
                    break;
                case RenderTreeFrameType.Component:
                    text += Add(frame.ComponentId, found);
                    i += frame.ComponentSubtreeLength - 1;
                    break;
                case RenderTreeFrameType.Element:
                    var end = i + frame.ElementSubtreeLength;
                    var name = frame.ElementName;
                    var attributes = new Dictionary<string, object?>();
                    var events = new Dictionary<string, ulong>();
                    for (i++; i < end && frames[i].FrameType == RenderTreeFrameType.Attribute; i++)
                    {
                        if (frames[i].AttributeEventHandlerId > 0) events[frames[i].AttributeName] = frames[i].AttributeEventHandlerId;
                        else attributes[frames[i].AttributeName] = frames[i].AttributeValue;
                    }
                    var place = found.Count;
                    var inside = Add(frames, i, end, found);
                    found.Insert(place, new Element(name, attributes, events, inside));
                    text += inside;
                    i = end - 1;
                    break;
            }
        }
        return text;
    }

    private void ThrowIfFailed()
    {
        if (error != null) ExceptionDispatchInfo.Throw(error);
    }

    protected override void HandleException(Exception exception) => error ??= exception;

    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
}
