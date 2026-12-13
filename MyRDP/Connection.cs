using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

internal interface IConnection : IDisposable
{
    Task StartAsync(Grid cell, string? password, CancellationToken token);
    void Show(bool visible);
}
