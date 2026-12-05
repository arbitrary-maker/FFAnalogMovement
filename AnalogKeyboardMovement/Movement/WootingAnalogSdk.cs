using System;
using System.Runtime.InteropServices;

namespace AnalogKeyboardMovement.Movement;

internal sealed class WootingAnalogSdk : IDisposable
{
    private const int KeycodeTypeVirtualKey = 2;
    private const int Success = 1;
    internal const int NoMappingResult = -1993;
    internal const int NoDevicesResult = -1999;
    internal const int DeviceDisconnectedResult = -1998;

    private readonly nint libraryHandle;
    private readonly InitialiseDelegate initialise;
    private readonly SetKeycodeModeDelegate setKeycodeMode;
    private readonly ReadAnalogDelegate readAnalog;
    private readonly UninitialiseDelegate uninitialise;
    private bool initialized;
    private bool disposed;

    private WootingAnalogSdk(nint libraryHandle)
    {
        this.libraryHandle = libraryHandle;
        initialise = GetExport<InitialiseDelegate>("wooting_analog_initialise");
        setKeycodeMode = GetExport<SetKeycodeModeDelegate>("wooting_analog_set_keycode_mode");
        readAnalog = GetExport<ReadAnalogDelegate>("wooting_analog_read_analog");
        uninitialise = GetExport<UninitialiseDelegate>("wooting_analog_uninitialise");
    }

    public static WootingAnalogSdk Initialize(string libraryPath)
    {
        if (string.IsNullOrWhiteSpace(libraryPath))
            throw new ArgumentException("Select the 64-bit Wooting Analog SDK distributable DLL.", nameof(libraryPath));

        var handle = NativeLibrary.Load(libraryPath);
        WootingAnalogSdk? sdk = null;
        try
        {
            sdk = new WootingAnalogSdk(handle);
            var deviceCount = sdk.initialise();
            if (deviceCount < 0)
                throw new InvalidOperationException($"Wooting Analog SDK initialization failed: {DescribeError(deviceCount)}.");

            sdk.initialized = true;
            var modeResult = sdk.setKeycodeMode(KeycodeTypeVirtualKey);
            if (modeResult != Success)
                throw new InvalidOperationException($"Wooting Analog SDK could not select Windows virtual-key codes: {DescribeError(modeResult)}.");

            return sdk;
        }
        catch
        {
            if (sdk is not null)
            {
                if (sdk.initialized)
                    sdk.uninitialise();
                NativeLibrary.Free(handle);
            }
            else
            {
                NativeLibrary.Free(handle);
            }

            throw;
        }
    }

    public float ReadAnalog(ushort key)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return readAnalog(key);
    }

    public static string DescribeError(int code)
    {
        return code switch
        {
            -1990 => "the SDK distributable could not find the system SDK",
            -1991 => "the installed SDK is incompatible",
            -1992 => "the requested feature is unavailable",
            -1993 => "no key mapping exists",
            -1994 => "an SDK function is missing",
            -1995 => "no analog keyboard plugins initialized",
            -1996 => "an SDK argument was invalid",
            -1997 => "the SDK reported a failure",
            -1998 => "the analog device disconnected",
            -1999 => "no analog devices are connected",
            -2000 => "the SDK is not initialized",
            _ => $"unknown SDK error ({code})",
        };
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        try
        {
            if (initialized)
            {
                var result = uninitialise();
                initialized = false;
                if (result != Success)
                    throw new InvalidOperationException($"Wooting Analog SDK uninitialization failed with code {result}.");
            }
        }
        finally
        {
            NativeLibrary.Free(libraryHandle);
        }
    }

    private T GetExport<T>(string name) where T : Delegate
    {
        var address = NativeLibrary.GetExport(libraryHandle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitialiseDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetKeycodeModeDelegate(int keycodeType);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate float ReadAnalogDelegate(ushort key);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UninitialiseDelegate();
}
