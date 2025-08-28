using System;
using ReactiveUI;

namespace ChatClient.ViewModels;

public class ViewModelBase : ReactiveObject, IDisposable
{
    private bool _disposed = false;

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
               
            }
            _disposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    ~ViewModelBase()
    {
        Dispose(false);
    }
}