using System;
using System.Text.Json;

namespace DeskWidgets;

internal interface IWidgetService : IDisposable
{
    void Remove(WidgetWindow window);
    bool TryHandleMessage(WidgetWindow window, string type, JsonElement message);
}
