namespace MechrevoLite.Hardware;

internal static class EcLogoCapability
{
	internal static bool Supported => false;
}

internal static class TongfangEcQuickSwitches
{
	internal static void ApplyPersistedUsbCharge(MechrevoHw hw) { }
	internal static void ApplyPersistedFnLock(MechrevoHw hw) { }
}

internal static class MicrophoneService
{
	internal static bool Available => false;
}

internal static class T14Mold
{
	internal static bool IsMold(out string mold)
	{
		mold = "";
		return false;
	}
}
