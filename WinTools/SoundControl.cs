using System;
using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using System.Windows.Forms;

namespace WinTools;

public enum SoundState
{
	On,
	/// <summary>Windows Audio is disabled (stays off after reboot until turned back on).</summary>
	Off,
	/// <summary>Stopped but not disabled; Windows may start it again.</summary>
	Stopped,
	Unknown
}

/// <summary>
/// Turns all PC sound off/on by disabling/enabling the Windows Audio service (Audiosrv).
/// Unlike muting, nothing can turn it back on: it stays off when WinTools closes and
/// after a reboot. Works on physical machines and in RDP sessions (Remote Audio).
/// Changing it needs admin rights, so the window/tray toggle runs
/// "WinTools.exe --sound off|on" elevated (UAC prompt).
/// Independent of keep-alive.
/// </summary>
internal static class SoundControl
{
	private const string ServiceName = "Audiosrv";

	public static SoundState GetState()
	{
		try
		{
			using ServiceController sc = new ServiceController(ServiceName);
			if (sc.StartType == ServiceStartMode.Disabled)
			{
				return SoundState.Off;
			}
			return (sc.Status == ServiceControllerStatus.Running || sc.Status == ServiceControllerStatus.StartPending) ? SoundState.On : SoundState.Stopped;
		}
		catch (Exception)
		{
			return SoundState.Unknown;
		}
	}

	public static string Describe(SoundState state)
	{
		switch (state)
		{
		case SoundState.On:
			return "Sound: On";
		case SoundState.Off:
			return "Sound: OFF (Windows Audio disabled)";
		case SoundState.Stopped:
			return "Sound: Off (Windows Audio stopped)";
		default:
			return "Sound: unknown";
		}
	}

	/// <summary>Does the change; must run elevated. Returns an error message, or null on success.</summary>
	public static string SetEnabled(bool on)
	{
		try
		{
			if (on)
			{
				RunSc("config " + ServiceName + " start= auto");
				using ServiceController sc = new ServiceController(ServiceName);
				if (sc.Status != ServiceControllerStatus.Running)
				{
					sc.Start();
					sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
				}
			}
			else
			{
				// Disable first so nothing can start it again, then stop it (and its dependents).
				RunSc("config " + ServiceName + " start= disabled");
				using ServiceController sc = new ServiceController(ServiceName);
				StopWithDependents(sc);
			}
			return null;
		}
		catch (Exception ex)
		{
			return ex.Message;
		}
	}

	private static void StopWithDependents(ServiceController sc)
	{
		sc.Refresh();
		if (sc.Status == ServiceControllerStatus.Stopped)
		{
			return;
		}
		foreach (ServiceController dep in sc.DependentServices)
		{
			using (dep)
			{
				dep.Refresh();
				if (dep.Status != ServiceControllerStatus.Stopped && dep.CanStop)
				{
					dep.Stop();
					dep.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
				}
			}
		}
		sc.Stop();
		sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
	}

	private static void RunSc(string arguments)
	{
		using Process p = Process.Start(new ProcessStartInfo("sc.exe", arguments)
		{
			CreateNoWindow = true,
			UseShellExecute = false,
			RedirectStandardOutput = true
		});
		string output = p.StandardOutput.ReadToEnd();
		p.WaitForExit();
		if (p.ExitCode != 0)
		{
			throw new InvalidOperationException("sc " + arguments + " failed (" + p.ExitCode + "): " + output.Trim());
		}
	}

	/// <summary>
	/// Runs "WinTools.exe --sound on|off" elevated and waits for it.
	/// Returns false if the user declined the UAC prompt.
	/// </summary>
	public static bool RequestElevated(bool on, out int exitCode)
	{
		exitCode = -1;
		try
		{
			using Process p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--sound " + (on ? "on" : "off"))
			{
				UseShellExecute = true,
				Verb = "runas",
				WindowStyle = ProcessWindowStyle.Hidden
			});
			p.WaitForExit();
			exitCode = p.ExitCode;
			return true;
		}
		catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
		{
			// The user said No to UAC.
			return false;
		}
	}
}
