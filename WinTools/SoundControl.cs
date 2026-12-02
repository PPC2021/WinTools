using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinTools;

/// <summary>
/// "Keep sound muted": mutes every active playback device (speakers, headphones,
/// RDP Remote Audio) and checks again several times a second, re-muting anything
/// that gets unmuted (by an app, Windows, or a new device such as an RDP reconnect).
/// No admin rights needed. Independent of keep-alive.
/// </summary>
internal sealed class SoundControl : IDisposable
{
	private const int CheckIntervalMs = 250;

	private readonly Thread thread;

	private readonly ManualResetEvent stop = new ManualResetEvent(initialState: false);

	private volatile bool keepMuted;

	private int remuteCount;

	private volatile int deviceCount = -1;

	private volatile bool allMuted;

	/// <summary>Set to true to mute and keep everything muted; false unmutes once and stops enforcing.</summary>
	public bool KeepMuted
	{
		get
		{
			return keepMuted;
		}
		set
		{
			if (keepMuted == value)
			{
				return;
			}
			keepMuted = value;
			if (value)
			{
				justEnabled = true;
			}
			else
			{
				pendingUnmute = true;
			}
		}
	}

	private volatile bool pendingUnmute;

	/// <summary>Just turned on: the first mute isn't counted as a re-mute.</summary>
	private volatile bool justEnabled;

	/// <summary>How many times something unmuted a device and WinTools muted it again.</summary>
	public int RemuteCount => Volatile.Read(ref remuteCount);

	/// <summary>Active playback devices seen at the last check (-1 before the first check).</summary>
	public int DeviceCount => deviceCount;

	/// <summary>All active playback devices were muted at the last check.</summary>
	public bool AllMuted => allMuted;

	public SoundControl()
	{
		thread = new Thread(Run)
		{
			IsBackground = true,
			Name = "WinTools sound"
		};
		thread.SetApartmentState(ApartmentState.MTA);
		thread.Start();
	}

	private void Run()
	{
		bool first = true;
		while (!stop.WaitOne(first ? 0 : CheckIntervalMs))
		{
			first = false;
			try
			{
				Check();
			}
			catch (Exception)
			{
				// Audio service restarting or no devices: try again next tick.
				deviceCount = 0;
			}
		}
	}

	private void Check()
	{
		bool enforce = keepMuted;
		bool unmute = pendingUnmute && !enforce;
		bool firstPass = enforce && justEnabled;
		IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
		IMMDeviceCollection devices = null;
		try
		{
			Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(EDataFlow.eRender, DEVICE_STATE_ACTIVE, out devices));
			Marshal.ThrowExceptionForHR(devices.GetCount(out uint count));
			bool everyMuted = count > 0;
			for (uint i = 0; i < count; i++)
			{
				IMMDevice device = null;
				object o = null;
				try
				{
					if (devices.Item(i, out device) != 0)
					{
						continue;
					}
					Guid iid = typeof(IAudioEndpointVolume).GUID;
					if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0)
					{
						continue;
					}
					IAudioEndpointVolume volume = (IAudioEndpointVolume)o;
					volume.GetMute(out bool muted);
					Guid context = Guid.Empty;
					if (enforce && !muted)
					{
						volume.SetMute(true, ref context);
						if (!firstPass)
						{
							Interlocked.Increment(ref remuteCount);
						}
						muted = true;
					}
					else if (unmute && muted)
					{
						volume.SetMute(false, ref context);
						muted = false;
					}
					everyMuted &= muted;
				}
				finally
				{
					if (o != null)
					{
						Marshal.ReleaseComObject(o);
					}
					if (device != null)
					{
						Marshal.ReleaseComObject(device);
					}
				}
			}
			deviceCount = (int)count;
			allMuted = everyMuted;
			if (unmute)
			{
				pendingUnmute = false;
			}
			if (firstPass)
			{
				justEnabled = false;
			}
		}
		finally
		{
			if (devices != null)
			{
				Marshal.ReleaseComObject(devices);
			}
			Marshal.ReleaseComObject(enumerator);
		}
	}

	public void ResetCount()
	{
		Interlocked.Exchange(ref remuteCount, 0);
	}

	public void Dispose()
	{
		stop.Set();
		thread.Join(1000);
		stop.Dispose();
	}

	// ---------- Core Audio interop ----------

	private const uint DEVICE_STATE_ACTIVE = 1;

	private const int CLSCTX_ALL = 23;

	private enum EDataFlow
	{
		eRender,
		eCapture,
		eAll
	}

	[ComImport]
	[Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
	private class MMDeviceEnumeratorComObject
	{
	}

	[ComImport]
	[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IMMDeviceEnumerator
	{
		[PreserveSig]
		int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);

		[PreserveSig]
		int GetDefaultAudioEndpoint(EDataFlow dataFlow, int role, out IMMDevice endpoint);

		[PreserveSig]
		int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);

		[PreserveSig]
		int RegisterEndpointNotificationCallback(IntPtr client);

		[PreserveSig]
		int UnregisterEndpointNotificationCallback(IntPtr client);
	}

	[ComImport]
	[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IMMDeviceCollection
	{
		[PreserveSig]
		int GetCount(out uint count);

		[PreserveSig]
		int Item(uint index, out IMMDevice device);
	}

	[ComImport]
	[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IMMDevice
	{
		[PreserveSig]
		int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object anInterface);

		[PreserveSig]
		int OpenPropertyStore(int access, out IntPtr properties);

		[PreserveSig]
		int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

		[PreserveSig]
		int GetState(out uint state);
	}

	[ComImport]
	[Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IAudioEndpointVolume
	{
		[PreserveSig]
		int RegisterControlChangeNotify(IntPtr notify);

		[PreserveSig]
		int UnregisterControlChangeNotify(IntPtr notify);

		[PreserveSig]
		int GetChannelCount(out uint count);

		[PreserveSig]
		int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);

		[PreserveSig]
		int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);

		[PreserveSig]
		int GetMasterVolumeLevel(out float levelDb);

		[PreserveSig]
		int GetMasterVolumeLevelScalar(out float level);

		[PreserveSig]
		int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);

		[PreserveSig]
		int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);

		[PreserveSig]
		int GetChannelVolumeLevel(uint channel, out float levelDb);

		[PreserveSig]
		int GetChannelVolumeLevelScalar(uint channel, out float level);

		[PreserveSig]
		int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);

		[PreserveSig]
		int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
	}
}
