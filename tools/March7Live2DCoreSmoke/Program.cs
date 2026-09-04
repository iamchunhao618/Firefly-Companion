using Live2DCSharpSDK.Framework;
using Live2DCSharpSDK.Framework.Model;
using System.Runtime.InteropServices;

string projectRoot = FindProjectRoot();
string mocPath = Path.Combine(projectRoot, "March-7th-Live2D", "三月七.moc3");

Assert(File.Exists(mocPath), "March 7th MOC3 file is missing.");
bool started = CubismFramework.StartUp(
    new NativeAllocator(),
    new CubismOption { LogFunction = _ => { }, LoggingLevel = LogLevel.Off });
Assert(started, "Live2D Cubism Core did not start.");

byte[] bytes = File.ReadAllBytes(mocPath);
Assert(CubismMoc.HasMocConsistencyFromUnrevivedMoc(bytes), "March 7th MOC3 consistency check failed.");

using CubismMoc moc = new(bytes);
float canvasWidth = moc.Model.GetCanvasWidth();
float canvasHeight = moc.Model.GetCanvasHeight();
Assert(moc.MocVersion > 0, "March 7th MOC3 version could not be identified.");
Assert(canvasWidth > 0 && canvasHeight > 0, "March 7th MOC3 reported an invalid canvas.");
Assert(moc.Model.GetDrawableCount() > 0, "March 7th MOC3 has no drawables.");
Assert(moc.Model.ParameterIds.Contains("ParamMouthOpenY", StringComparer.Ordinal),
    "March 7th MOC3 is missing ParamMouthOpenY for lip-sync.");

Console.WriteLine(
    $"March 7th Live2D Core smoke passed: moc v{moc.MocVersion}, " +
    $"canvas {canvasWidth:0.##}x{canvasHeight:0.##}, " +
    $"drawables {moc.Model.GetDrawableCount()}, parameters {moc.Model.ParameterIds.Count}.");

static string FindProjectRoot()
{
    DirectoryInfo? directory = new(Environment.CurrentDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Firefly.slnx")))
            return directory.FullName;
        directory = directory.Parent;
    }

    throw new InvalidOperationException("Project root was not found.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed unsafe class NativeAllocator : ICubismAllocator
{
    public IntPtr Allocate(int size) => (IntPtr)NativeMemory.AllocZeroed((nuint)size);

    public void Deallocate(IntPtr memory) => NativeMemory.Free((void*)memory);

    public IntPtr AllocateAligned(int size, int alignment) =>
        (IntPtr)NativeMemory.AlignedAlloc((nuint)size, (nuint)alignment);

    public void DeallocateAligned(IntPtr memory) => NativeMemory.AlignedFree((void*)memory);
}
