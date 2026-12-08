using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Integrations.Files;
using Microsoft.Win32.SafeHandles;

[SupportedOSPlatform("windows")]
internal static class StagingIisJournalProbe
{
    private const string FixtureName = "fluxknowledge-direct-journal-fixture.txt";
    private const string ImageName = "direct-journal-trial.vhdx";
    private const int BufferLength = 8192;
    private const uint HostVolumes = 1;
    private const uint VhdxDeviceType = 3;

    internal static WindowsSourceChangeJournalReader CreateConfiguredReader(LiveRootLayout layout, string approvedVolume)
    {
        if (!string.Equals(layout.Root, @"I:\Codex Workspaces\Staging\FluxKnowledge\SourceLifecycleRecovery",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The direct journal trial requires its owned staging root.");
        var image = Path.Combine(layout.RuntimeRoot, ImageName);
        var binding = Path.Combine(layout.RuntimeRoot, "direct-journal-volume.txt");
        var safety = new LiveRootStorageSafety(layout, FileSystemLiveRootPathInspector.Instance);
        safety.ValidateBeforeIo(image);
        safety.ValidateBeforeIo(binding);
        var volume = WindowsSourceChangeJournalReader.CanonicalVolume(@"V:\");
        using var bindingStream = new FileStream(binding, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (bindingStream.Length is < 1 or > 128) throw new InvalidOperationException("The staging volume binding is invalid.");
        using var text = new StreamReader(bindingStream);
        var imageHost = WindowsSourceChangeJournalReader.CanonicalVolume(image);
        if (!string.Equals(volume, text.ReadToEnd().Trim(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(volume, approvedVolume, StringComparison.OrdinalIgnoreCase) || volume == imageHost)
            throw new InvalidOperationException("The configured journal volume differs from the isolated staging volume.");
        var relativeImage = Path.GetRelativePath(Path.GetPathRoot(image)!, image);
        return new WindowsSourceChangeJournalReader(handle => RequireImage(handle, imageHost, relativeImage));
    }

    internal static async Task<IResult> ReadAsync(LiveRootLayout layout, CancellationToken cancellationToken)
    {
        if (!string.Equals(Path.GetFileName(layout.Root), "SourceLifecycleRecovery", StringComparison.Ordinal) ||
            !string.Equals(layout.Root, @"I:\Codex Workspaces\Staging\FluxKnowledge\SourceLifecycleRecovery",
                StringComparison.OrdinalIgnoreCase))
            return Results.NotFound();

        var runtime = Path.Combine(layout.Root, "Runtime");
        var image = Path.Combine(runtime, ImageName);
        var volumeBinding = Path.Combine(runtime, "direct-journal-volume.txt");
        var safety = new LiveRootStorageSafety(layout, FileSystemLiveRootPathInspector.Instance);
        try
        {
            safety.ValidateBeforeIo(image);
            safety.ValidateBeforeIo(volumeBinding);
            using var binding = new FileStream(volumeBinding, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (binding.Length is < 1 or > 128) return Results.BadRequest();
            using var text = new StreamReader(binding);
            var recordedVolume = (await text.ReadToEndAsync(cancellationToken)).Trim();
            var volume = WindowsSourceChangeJournalReader.CanonicalVolume(@"V:\");
            var imageHost = WindowsSourceChangeJournalReader.CanonicalVolume(image);
            if (!string.Equals(recordedVolume, volume, StringComparison.OrdinalIgnoreCase) || volume == imageHost)
                return Results.Conflict();
            using var imageLease = File.OpenHandle(image, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var relativeImage = Path.GetRelativePath(Path.GetPathRoot(image)!, image);
            var reader = new WindowsSourceChangeJournalReader(handle => RequireImage(handle, imageHost, relativeImage));

            var capability = await reader.QueryAsync(volume, cancellationToken);
            var first = Math.Max(capability.FirstUsn, capability.LowestValidUsn);
            var cursor = new JournalCursor(volume, capability.JournalId, first);
            var page = await reader.ReadAsync(cursor, 65536, cancellationToken);
            var fixtureRecords = page.Changes.Count(change =>
                string.Equals(change.Name, FixtureName, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(new { queryVerified = true, readVerified = true, records = page.Changes.Count, fixtureRecords });
        }
        catch (Exception failure) when (failure is UnauthorizedAccessException or IOException or Win32Exception or ArgumentException)
        {
            return Results.Json(new { reason = failure is Win32Exception native ? "native-" + native.NativeErrorCode : "staging-journal-binding-unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static void RequireImage(SafeFileHandle volume, string expectedHost, string expectedRelativeImage)
    {
        var buffer = Marshal.AllocHGlobal(BufferLength);
        try
        {
            Marshal.WriteInt32(buffer, 0, 2); // STORAGE_DEPENDENCY_INFO_VERSION_2
            var status = GetStorageDependencyInformation(volume, HostVolumes, BufferLength, buffer, out var size);
            if (status != 0) throw new Win32Exception((int)status);
            if (size < 8 + Marshal.SizeOf<StorageDependency>() || size > BufferLength || Marshal.ReadInt32(buffer, 4) != 1)
                throw new IOException("The staging volume has no unique virtual disk backing.");
            var row = Marshal.PtrToStructure<StorageDependency>(buffer + 8);
            var host = ReadString(row.HostVolume, buffer, size);
            var relative = ReadString(row.RelativePath, buffer, size);
            if (row.DeviceType != VhdxDeviceType || row.AncestorLevel != 0 ||
                !string.Equals(host?.TrimEnd('\\'), expectedHost.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(relative?.TrimStart('\\'), expectedRelativeImage, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The staging volume is not backed by its owned VHDX.");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? ReadString(IntPtr value, IntPtr buffer, uint size)
    {
        var offset = value.ToInt64() - buffer.ToInt64();
        if (offset < 0 || offset >= size || (offset & 1) != 0) return null;
        var length = 0;
        while (offset + length + sizeof(char) <= size)
        {
            if (Marshal.ReadInt16(value, length) == 0)
                return Marshal.PtrToStringUni(value, length / sizeof(char));
            length += sizeof(char);
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDependency
    {
        public uint Flags;
        public uint ProviderFlags;
        public uint DeviceType;
        public Guid Vendor;
        public uint AncestorLevel;
        public IntPtr DeviceName;
        public IntPtr HostVolume;
        public IntPtr DependentVolume;
        public IntPtr RelativePath;
    }

    [DllImport("virtdisk.dll")]
    private static extern uint GetStorageDependencyInformation(SafeFileHandle handle, uint flags, uint size,
        IntPtr storageDependencyInfo, out uint sizeUsed);
}
