using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace MechrevoLite.Gpu;

/// <summary>NVIDIA 独显节点的 PnP 状态（不触发任何 NVAPI/NVML 调用）。</summary>
public enum DgpuPnpState
{
	Unknown = 0,
	Absent,
	Disabled,
	ActiveD0,
	Asleep
}

/// <summary>
/// 通过 CfgMgr32/SetupAPI 直接读/改 NVIDIA 显示适配器的设备节点。
/// <para>热切换必须落到 <c>CM_Disable_DevNode</c>：ACPI 侧“核显省电”只改固件档位，
/// Hybrid 下独显仍挂在 PCIe 上，NVAPI 轮询会不断唤醒根端口。</para>
/// </summary>
public static class DgpuDeviceControl
{
	private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

	private const uint CmGetIdListFilterPresent = 256u;

	private const uint CmGetIdListFilterClass = 512u;

	private const int CrSuccess = 0;

	private const int CrBufferSmall = 26;

	private const uint DnStarted = 8u;

	private const uint CmProbDisabled = 22u;

	private const int DigcfPresent = 2;

	private const uint DifPropertyChange = 0x12u;

	private const uint DicsDisable = 2u;

	private const uint DicsEnable = 1u;

	private const uint DicsFlagGlobal = 1u;

	private static readonly Guid DisplayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");

	/// <summary>DEVPKEY_Device_PowerData。</summary>
	private static readonly Guid PowerDataKey = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0");

	private const uint PowerDataPid = 10;

	/// <summary>PowerDeviceD0（DEVICE_POWER_STATE 枚举：Unspecified=0, D0=1）。</summary>
	private const int PowerDeviceD0 = 1;

	private static readonly string[] NvServices =
	{
		"NVDisplay.ContainerLocalSystem",
		"NvContainerLocalSystem"
	};

	private static readonly object CacheGate = new object();
	private static DgpuPnpState _cachedState = DgpuPnpState.Unknown;
	private static long _cacheTick;

	/// <summary>禁用前回调（UI 注入：杀非系统 dGPU 应用），保证先于 <c>CM_Disable_DevNode</c> 执行。</summary>
	public static Action? BeforeDisable { get; set; }

	public static DgpuPnpState Read(bool force = false)
	{
		lock (CacheGate)
		{
			long now = Environment.TickCount64;
			if (!force && now - _cacheTick < 1000)
			{
				return _cachedState;
			}
			_cachedState = ReadCore();
			_cacheTick = now;
			return _cachedState;
		}
	}

	public static void Invalidate()
	{
		lock (CacheGate)
		{
			_cacheTick = 0;
		}
	}

	public static bool IsDisabled()
	{
		DgpuPnpState state = Read();
		return state == DgpuPnpState.Disabled || state == DgpuPnpState.Absent;
	}

	private static DgpuPnpState ReadCore()
	{
		try
		{
			string[] ids = NvidiaDeviceIds();
			if (ids.Length == 0)
			{
				return DgpuPnpState.Absent;
			}
			bool started = false;
			bool disabled = false;
			foreach (string id in ids)
			{
				if (CM_Locate_DevNodeW(out uint devInst, id, 0u) != 0)
				{
					continue;
				}
				if (CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0u) != 0)
				{
					continue;
				}
				if ((status & DnStarted) != 0)
				{
					started = true;
				}
				else if (problem == CmProbDisabled)
				{
					disabled = true;
				}
			}
			if (started)
			{
				bool? d0 = ReadMostRecentD0(ids);
				if (d0 == false)
				{
					return DgpuPnpState.Asleep;
				}
				return DgpuPnpState.ActiveD0;
			}
			if (disabled)
			{
				return DgpuPnpState.Disabled;
			}
			return DgpuPnpState.Unknown;
		}
		catch
		{
			return DgpuPnpState.Unknown;
		}
	}

	/// <summary>
	/// 禁用所有 NVIDIA 显示设备节点；已禁用视为成功。
	/// <para>顺序：停 NVIDIA 容器服务（释放句柄）→ <c>CM_Disable_DevNode</c> →
	/// 失败时走 <c>SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, DICS_DISABLE)</c> 兜底。</para>
	/// </summary>
	public static bool TryDisable(out string detail)
	{
		detail = "";
		try
		{
			Invalidate();
			if (Read(force: true) == DgpuPnpState.Disabled)
			{
				detail = "already disabled";
				return true;
			}
			string[] ids = NvidiaDeviceIds();
			if (ids.Length == 0)
			{
				detail = "no NVIDIA display node present";
				return false;
			}
			BeforeDisable?.Invoke();
			string serviceDetail = StopNvServices();
			foreach (string id in ids)
			{
				if (CM_Locate_DevNodeW(out uint devInst, id, 0u) != 0)
				{
					detail += (detail.Length == 0 ? "" : "; ") + id + " locate failed";
					continue;
				}
				int cr = CM_Disable_DevNode(devInst, 0u);
				detail += (detail.Length == 0 ? "" : "; ") + id + " CM_Disable=" + ConfigRetName(cr);
				bool ok = cr == CrSuccess;
				if (!ok)
				{
					// 自持句柄/服务 veto 时 CM 返回 CR_REMOVE_VETOED：改走 class installer。
					bool fallback = TryChangeViaSetupDi(id, DicsDisable, out uint installerError);
					detail += " · fallback=" + fallback + " (0x" + installerError.ToString("X") + ")";
					ok = fallback;
				}
			}
			Invalidate();
			DgpuPnpState final = Read(force: true);
			if (serviceDetail.Length > 0)
			{
				detail += " · services: " + serviceDetail;
			}
			detail += " · state=" + final;
			// 只认 PnP 实测结果：CM 返回成功但回读未停用，不算成功。
			return final == DgpuPnpState.Disabled || final == DgpuPnpState.Absent;
		}
		catch (Exception ex)
		{
			detail = ex.GetType().Name + ": " + ex.Message;
			return false;
		}
	}

	/// <summary>重新启用 NVIDIA 显示设备节点，并拉起被停掉的容器服务。</summary>
	public static bool TryEnable(out string detail)
	{
		detail = "";
		try
		{
			string[] ids = NvidiaDeviceIds();
			if (ids.Length == 0)
			{
				detail = "no NVIDIA display node present";
				return false;
			}
			bool any = false;
			foreach (string id in ids)
			{
				if (CM_Locate_DevNodeW(out uint devInst, id, 0u) != 0)
				{
					continue;
				}
				int cr = CM_Enable_DevNode(devInst, 0u);
				detail += (detail.Length == 0 ? "" : "; ") + id + " CM_Enable=0x" + cr.ToString("X");
				bool ok = cr == CrSuccess;
				if (!ok)
				{
					bool fallback = TryChangeViaSetupDi(id, DicsEnable, out uint installerError);
					detail += " · fallback=" + fallback + " (0x" + installerError.ToString("X") + ")";
					ok = fallback;
				}
				any |= ok;
			}
			StartNvServices();
			Invalidate();
			detail += " · state=" + Read(force: true);
			return any;
		}
		catch (Exception ex)
		{
			detail = ex.GetType().Name + ": " + ex.Message;
			return false;
		}
	}

	private static string ConfigRetName(int cr) => cr switch
	{
		CrSuccess => "CR_SUCCESS(0x0)",
		0x0A => "CR_DEVNODE_HAS_REQS(0xA)",
		0x0D => "CR_NO_SUCH_DEVNODE(0xD)",
		0x17 => "CR_REMOVE_VETOED(0x17)",
		0x18 => "CR_NEED_RESTART(0x18)",
		0x33 => "CR_ACCESS_DENIED(0x33)",
		_ => "0x" + cr.ToString("X")
	};

	private static string StopNvServices()
	{
		StringBuilder sb = new StringBuilder();
		foreach (string service in NvServices)
		{
			try
			{
				using Process process = Process.Start(new ProcessStartInfo("sc.exe", "stop " + service)
				{
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				});
				if (process != null)
				{
					process.WaitForExit(3000);
					sb.Append(service).Append("=stop(0x").Append(process.ExitCode.ToString("X")).Append("); ");
				}
			}
			catch (Exception ex)
			{
				sb.Append(service).Append('=').Append(ex.GetType().Name).Append("; ");
			}
		}
		// 容器服务退出后句柄才会真正落掉，给驱动一点收尾时间。
		System.Threading.Thread.Sleep(400);
		return sb.ToString();
	}

	private static void StartNvServices()
	{
		foreach (string service in NvServices)
		{
			try
			{
				using Process? process = Process.Start(new ProcessStartInfo("sc.exe", "start " + service)
				{
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				});
				process?.WaitForExit(4000);
			}
			catch
			{
			}
		}
	}

	private static bool TryChangeViaSetupDi(string instanceId, uint stateChange, out uint error)
	{
		error = 0;
		Guid displayClass = DisplayClass;
		IntPtr set = SetupDiGetClassDevsW(ref displayClass, null, IntPtr.Zero, DigcfPresent);
		if (set == new IntPtr(-1))
		{
			error = 0xFFFFFFFFu;
			return false;
		}
		try
		{
			SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
			data.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();
			for (uint index = 0; SetupDiEnumDeviceInfo(set, index, ref data); index++)
			{
				StringBuilder sb = new StringBuilder(512);
				if (!SetupDiGetDeviceInstanceIdW(set, ref data, sb, (uint)sb.Capacity, out _))
				{
					continue;
				}
				if (!string.Equals(sb.ToString(), instanceId, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				SP_PROPCHANGE_PARAMS parameters = new SP_PROPCHANGE_PARAMS
				{
					ClassInstallHeader = new SP_CLASSINSTALL_HEADER
					{
						cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
						InstallFunction = DifPropertyChange
					},
					StateChange = stateChange,
					Scope = DicsFlagGlobal,
					HwProfile = 0u
				};
				if (!SetupDiSetClassInstallParamsW(set, ref data, ref parameters, (uint)Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()))
				{
					error = (uint)Marshal.GetLastWin32Error();
					return false;
				}
				bool ok = SetupDiCallClassInstaller(DifPropertyChange, set, ref data);
				if (!ok)
				{
					error = (uint)Marshal.GetLastWin32Error();
				}
				return ok;
			}
			return false;
		}
		finally
		{
			SetupDiDestroyDeviceInfoList(set);
		}
	}

	private static string[] NvidiaDeviceIds()
	{
		return PresentDisplayDeviceIds()
			.Where(id => id.StartsWith("PCI\\VEN_10DE", StringComparison.OrdinalIgnoreCase))
			.ToArray();
	}

	private static string[] PresentDisplayDeviceIds()
	{
		for (int attempt = 0; attempt < 3; attempt++)
		{
			uint flags = CmGetIdListFilterPresent | CmGetIdListFilterClass;
			if (CM_Get_Device_ID_List_SizeW(out uint length, DisplayClassGuid, flags) != 0)
			{
				throw new System.ComponentModel.Win32Exception("CM_Get_Device_ID_List_Size failed");
			}
			if (length <= 1)
			{
				return Array.Empty<string>();
			}
			char[] buffer = new char[length];
			int cr = CM_Get_Device_ID_ListW(DisplayClassGuid, buffer, length, flags);
			if (cr == CrSuccess)
			{
				return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
			}
			if (cr != CrBufferSmall)
			{
				throw new System.ComponentModel.Win32Exception($"CM_Get_Device_ID_List failed: 0x{cr:X}");
			}
		}
		throw new System.ComponentModel.Win32Exception("CM_Get_Device_ID_List kept growing");
	}

	/// <summary>返回 true=D0；false=非 D0；null=读不到（不据此判断睡眠，避免误杀）。</summary>
	private static bool? ReadMostRecentD0(string[] ids)
	{
		Guid displayClass = DisplayClass;
		IntPtr set = SetupDiGetClassDevsW(ref displayClass, null, IntPtr.Zero, DigcfPresent);
		if (set == new IntPtr(-1))
		{
			return null;
		}
		try
		{
			SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
			data.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();
			for (uint index = 0; SetupDiEnumDeviceInfo(set, index, ref data); index++)
			{
				StringBuilder sb = new StringBuilder(512);
				if (!SetupDiGetDeviceInstanceIdW(set, ref data, sb, (uint)sb.Capacity, out _))
				{
					continue;
				}
				string instance = sb.ToString();
				if (!ids.Any(id => string.Equals(id, instance, StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}
				DevPropKey key = new DevPropKey { fmtid = PowerDataKey, pid = PowerDataPid };
				byte[] buffer = new byte[128];
				if (!SetupDiGetDevicePropertyW(set, ref data, ref key, out _, buffer, (uint)buffer.Length, out uint required, 0u))
				{
					return null;
				}
				if (required < 8)
				{
					return null;
				}
				// CM_POWER_DATA：PD_Size(4) 之后是 PD_MostRecentPowerState(4)。
				int powerState = BitConverter.ToInt32(buffer, 4);
				// PowerDeviceUnspecified(0) 表示驱动未上报电源状态，不能误判为睡眠（否则会误杀 dGPU 遥测）。
				if (powerState == 0)
				{
					return null;
				}
				return powerState == PowerDeviceD0;
			}
			return null;
		}
		finally
		{
			SetupDiDestroyDeviceInfoList(set);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DevPropKey
	{
		public Guid fmtid;
		public uint pid;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SP_DEVINFO_DATA
	{
		public uint cbSize;
		public Guid ClassGuid;
		public uint DevInst;
		public IntPtr Reserved;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SP_CLASSINSTALL_HEADER
	{
		public uint cbSize;
		public uint InstallFunction;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SP_PROPCHANGE_PARAMS
	{
		public SP_CLASSINSTALL_HEADER ClassInstallHeader;
		public uint StateChange;
		public uint Scope;
		public uint HwProfile;
	}

	[DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
	private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

	[DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
	private static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint bufferLength, uint flags);

	[DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
	private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

	[DllImport("cfgmgr32.dll")]
	private static extern int CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

	[DllImport("cfgmgr32.dll")]
	private static extern int CM_Disable_DevNode(uint devInst, uint flags);

	[DllImport("cfgmgr32.dll")]
	private static extern int CM_Enable_DevNode(uint devInst, uint flags);

	[DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, int flags);

	[DllImport("setupapi.dll", SetLastError = true)]
	private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

	[DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

	[DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool SetupDiGetDevicePropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref DevPropKey propertyKey, out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

	[DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool SetupDiSetClassInstallParamsW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref SP_PROPCHANGE_PARAMS classInstallParams, uint classInstallParamsSize);

	[DllImport("setupapi.dll", SetLastError = true)]
	private static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

	[DllImport("setupapi.dll", SetLastError = true)]
	private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
}
