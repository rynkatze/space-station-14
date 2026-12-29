using System;
using System.IO;
using System.Runtime.Loader;

// Run from a folder that holds the built client and its libraries. A release build of the client is a library, so something has to start it.
var dir = Environment.CurrentDirectory;
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var path = Path.Combine(dir, $"{name.Name}.dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
Client.Run(args);

// In its own method, so that it isn't resolved until the handler above is in place.
internal static class Client
{
    public static void Run(string[] args)
    {
        Robust.Client.ContentStart.StartLibrary(args, new Robust.Client.GameControllerOptions { Sandboxing = false });
    }
}
