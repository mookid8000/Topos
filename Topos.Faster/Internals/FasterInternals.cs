using System;
using System.Reflection;
using FASTER.core;
using FASTER.devices;

namespace Topos.Internals;

/// <summary>
/// Reflection-based access to a couple of FASTER internals that are needed to detect failures that FASTER otherwise
/// hides. FASTER 2.6.5 is (as of this writing) the final FASTER release, so these are not expected to move - but
/// <c>TestFasterInternals</c> verifies that they can be found, so an upgrade that breaks them will be detected.
/// </summary>
static class FasterInternals
{
    const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    static readonly FieldInfo CannedExceptionField = typeof(FasterLog).GetField("cannedException", InstanceFlags);

    static readonly PropertyInfo StorageErrorHandlerProperty = typeof(AzureStorageDevice).GetProperty("StorageErrorHandler", InstanceFlags);

    public static bool CanGetCannedException => CannedExceptionField != null;

    public static bool CanGetStorageErrorHandler => StorageErrorHandlerProperty != null;

    /// <summary>
    /// Gets the exception that FasterLog has "canned", i.e. the error that has put the log into a permanently failed
    /// state (after which commits and enqueues throw, and iterators' WaitAsync spins forever). Returns null if the log
    /// has not failed, or if the field could not be found.
    /// </summary>
    public static Exception GetCannedException(FasterLog log)
    {
        if (CannedExceptionField == null) return null;

        try
        {
            return CannedExceptionField.GetValue(log) as Exception;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the storage error handler of the Azure storage device. Once it has been terminated (lease lost, an operation
    /// hanging for more than 90 s, or a non-transient storage error), the device is permanently dead, and - because of a
    /// bug in FASTER - all subsequent writes are reported as successful even though nothing is written.
    /// </summary>
    public static IStorageErrorHandler GetStorageErrorHandler(AzureStorageDevice device)
    {
        if (StorageErrorHandlerProperty == null) return null;

        try
        {
            return StorageErrorHandlerProperty.GetValue(device) as IStorageErrorHandler;
        }
        catch
        {
            return null;
        }
    }
}
