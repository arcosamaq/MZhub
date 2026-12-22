using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Autodesk.Navisworks.Api.Automation;

/// <summary>
/// Starts a private, hidden Navisworks with the add-in loaded, for live tests.
/// Usage: LiveHost navisworksDir addInDll stopFile model [model...]
/// Prints "READY pid" and keeps running until stopFile appears. It refuses to continue unless a new
/// Navisworks process appeared, so it can never act on a session somebody is working in.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            var file = Path.Combine(args[0], new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        return Run(args);
    }

    private static int Run(string[] args)
    {
        int[] Pids() => Process.GetProcessesByName("Roamer").Select(p => p.Id).ToArray();
        var before = Pids();
        var app = new NavisworksApplication();
        var added = Pids().Except(before).ToArray();
        if (added.Length != 1)
        {
            Console.WriteLine("ABORT expected one new Navisworks process, found " + added.Length);
            Environment.Exit(2); // without Dispose, which could close a session we do not own
        }
        try
        {
            app.DisableProgress();
            app.AddPluginAssembly(args[1]);
            app.OpenFile(args[3], args.Skip(4).ToArray());
            app.ExecuteAddInPlugin("NavisworksMcp.Status.NMCP");
            Console.WriteLine("READY " + added[0]);
            while (!File.Exists(args[2])) Thread.Sleep(300);
            return 0;
        }
        catch (Exception e) { Console.WriteLine("FAILED " + e); return 1; }
        finally { app.Dispose(); Console.WriteLine("CLOSED"); }
    }
}