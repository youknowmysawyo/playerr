using System;
using System.IO;
using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace playerr.Library
{
    /// <summary>
    /// Получает устойчивый идентификатор физического файла Windows.
    ///
    /// Идентификатор не зависит от имени файла и его пути, поэтому
    /// сохраняется при переименовании и перемещении в пределах одного тома.
    /// </summary>
    internal static class PhysicalFileIdentityReader
    {
        public static string Read(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "Путь к физическому файлу не может быть пустым.",
                    nameof(filePath));
            }

            try
            {
                using SafeFileHandle handle = File.OpenHandle(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                if (!GetFileInformationByHandle(
                    handle,
                    out ByHandleFileInformation information))
                {
                    throw new Win32Exception(
                        Marshal.GetLastWin32Error());
                }

                ulong fileIndex =
                    ((ulong)information.FileIndexHigh << 32) |
                    information.FileIndexLow;

                ulong creationTime =
                    ((ulong)information.CreationTime.HighDateTime << 32) |
                    information.CreationTime.LowDateTime;

                if (fileIndex == 0 ||
                    information.VolumeSerialNumber == 0)
                {
                    throw new IOException(
                        "Файловая система не предоставила устойчивый " +
                        "идентификатор физического файла.");
                }

                // Время создания дополняет номер файла: файловая система
                // может повторно использовать освобождённый FileIndex.
                return
                    information.VolumeSerialNumber.ToString("X8") +
                    ":" +
                    fileIndex.ToString("X16") +
                    ":" +
                    creationTime.ToString("X16");
            }
            catch (Win32Exception exception)
            {
                throw new IOException(
                    "Не удалось получить физический идентификатор файла '" +
                    filePath +
                    "'.",
                    exception);
            }
        }

        [DllImport(
            "kernel32.dll",
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle fileHandle,
            out ByHandleFileInformation fileInformation);

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public NativeFileTime CreationTime;
            public NativeFileTime LastAccessTime;
            public NativeFileTime LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeFileTime
        {
            public uint LowDateTime;
            public uint HighDateTime;
        }
    }
}
