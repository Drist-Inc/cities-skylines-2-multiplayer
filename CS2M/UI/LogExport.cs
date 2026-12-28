using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using CS2M.Helpers;

namespace CS2M.UI
{
    public partial class UISystem
    {
        private ValueBinding<string> _logStatus;
        private Task<string> _export;

        private void RegisterLogExport()
        {
            AddBinding(_logStatus = new ValueBinding<string>(Mod.Name, "LogExportStatus", ""));
            AddBinding(new TriggerBinding(Mod.Name, "ExportLogs", ExportLogs));
        }

        private void ExportLogs()
        {
            if (_export != null) return;
            _logStatus.Update("busy");
            string profile = UnityEngine.Application.persistentDataPath;
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _export = result.Task;
            try
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        string path = LogSaveDialog.ChoosePath();
                        if (path != null) LogArchive.Save(profile, path);
                        result.TrySetResult(path == null ? "" : "saved");
                    }
                    catch (Exception ex) { result.TrySetException(ex); }
                }) { IsBackground = true, Name = "CS2M log export" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch (Exception ex) { result.TrySetException(ex); }
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (_nameEdited.IsRunning && _nameEdited.ElapsedMilliseconds >= 750)
            {
                _nameEdited.Reset();
                if (!string.IsNullOrWhiteSpace(_username.value)) _playerNames.Save(_username.value);
            }
            ChatPanel.TickResyncWait();
            TickTransferDetails();
            CheckMenuVisibility();
            TickMapIndicators();
            TickCoopPanel();
            TickUpdates();
            if (_export == null || !_export.IsCompleted) return;
            var completed = _export;
            _export = null;
            if (completed.IsFaulted)
            {
                Log.Warn($"Failed to export logs: {completed.Exception?.GetBaseException().Message}");
                _logStatus.Update("failed");
            }
            else _logStatus.Update(completed.Result);
        }
    }

    // Unity does not ship Windows Forms. Invoke the standard Unicode Save As dialog
    // on an STA thread, keeping all Unity and UI calls on the main thread.
    internal static class LogSaveDialog
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileName
        {
            public int Size;
            public IntPtr Owner, Instance;
            public string Filter;
            public IntPtr CustomFilter;
            public int MaxCustomFilter, FilterIndex;
            public IntPtr File;
            public int MaxFile;
            public IntPtr FileTitle;
            public int MaxFileTitle;
            public string InitialDir, Title;
            public int Flags;
            public ushort FileOffset, FileExtension;
            public string DefaultExt;
            public IntPtr CustomData, Hook, TemplateName, Reserved;
            public int ReservedValue, FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool GetSaveFileNameW(ref OpenFileName dialog);

        [DllImport("comdlg32.dll", ExactSpelling = true)]
        private static extern int CommDlgExtendedError();

        internal static string ChoosePath()
        {
            const int capacity = 32768;
            var dialog = new OpenFileName
            {
                Size = Marshal.SizeOf(typeof(OpenFileName)),
                Filter = "ZIP (*.zip)\0*.zip\0\0",
                FilterIndex = 1,
                DefaultExt = "zip",
                MaxFile = capacity,
                // EXPLORER | PATHMUSTEXIST | NOCHANGEDIR | OVERWRITEPROMPT | DONTADDTORECENT
                Flags = 0x80000 | 0x800 | 0x8 | 0x2 | 0x2000000,
                File = Marshal.AllocHGlobal(capacity * sizeof(char))
            };
            try
            {
                var name = $"CS2M-logs-{DateTime.Now:yyyyMMdd-HHmmss}.zip\0".ToCharArray();
                Marshal.Copy(name, 0, dialog.File, name.Length);
                if (!GetSaveFileNameW(ref dialog))
                {
                    int error = CommDlgExtendedError();
                    if (error == 0) return null;
                    throw new IOException($"Save dialog error {error}");
                }
                string path = Marshal.PtrToStringUni(dialog.File);
                if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Please use the .zip file extension.");
                return path;
            }
            finally { Marshal.FreeHGlobal(dialog.File); }
        }
    }
}
