using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using GreenMagic;
using MahApps.Metro.Controls;
using Styx;
using Styx.Offsets;
using Styx.WoWInternals;

namespace CopilotBuddy.UI
{
    /// <summary>
    /// Process selector dialog shown when multiple WoW instances are running.
    /// Ported from HB 4.3.4 ProcessSelectorWindow with 6.2.3 improvements.
    /// </summary>
    public partial class ProcessSelectorWindow : MetroWindow
    {
        #region Fields

        private readonly List<ProcessEntry> _processes = new List<ProcessEntry>();

        #endregion

        #region Constructor

        public ProcessSelectorWindow()
        {
            InitializeComponent();
            RefreshProcesses();
        }

        #endregion

        #region Properties

        /// <summary>The selected process entry, set when user clicks Select.</summary>
        public ProcessEntry? Entry { get; set; }

        #endregion

        #region Button Handlers

        private void btnRefresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshProcesses();
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            // Release all mutexes on cancel
            foreach (var pe in _processes)
                pe.Mutex?.Close();
            _processes.Clear();
            DialogResult = false;
        }

        private void btnSelect_Click(object sender, RoutedEventArgs e)
        {
            Entry = cbProcesses.SelectedItem as ProcessEntry;
            // Release mutexes for non-selected entries before closing
            foreach (var pe in _processes)
            {
                if (pe != Entry)
                    pe.Mutex?.Close();
            }
            DialogResult = true;
        }

        #endregion

        #region Process Enumeration

        /// <summary>
        /// Enumerates all WoW.exe processes, reads character names from memory,
        /// filters out processes already claimed by another CopilotBuddy instance,
        /// and populates the combo box.
        /// Pattern from HB 4.3.4 ProcessSelectorWindow.RefreshProcesses().
        /// </summary>
        private void RefreshProcesses()
        {
            // Close previously held mutexes
            foreach (var pe in _processes)
                pe.Mutex?.Close();

            _processes.Clear();
            cbProcesses.Items.Clear();

            foreach (DiscoveredWoWProcess proc in WoWProcessDiscovery.EnumerateLoggedInProcesses())
            {
                try
                {
                    Mutex mutex = ProcessMutex.Create(proc.ProcessId, out bool createdNew);
                    if (!createdNew)
                    {
                        mutex.Close();
                        continue;
                    }

                    var entry = new ProcessEntry(proc.DisplayName, proc.ProcessId, mutex);
                    _processes.Add(entry);
                    cbProcesses.Items.Add(entry);
                }
                catch
                {
                }
            }

            if (cbProcesses.Items.Count > 0)
                cbProcesses.SelectedIndex = 0;
        }

        #endregion

        #region Nested Types

        /// <summary>
        /// Represents a WoW process available for attachment.
        /// Ported from HB 4.3.4 ProcessSelectorWindow.ProcessEntry.
        /// </summary>
        public class ProcessEntry
        {
            private readonly string _characterName;

            public ProcessEntry(string characterName, int processId, Mutex mutex)
            {
                _characterName = characterName;
                ProcessId = processId;
                Mutex = mutex;
            }

            /// <summary>The WoW process ID.</summary>
            public readonly int ProcessId;

            /// <summary>The mutex claiming ownership of this process.</summary>
            public readonly Mutex Mutex;

            public override string ToString()
            {
                return $"PID: {ProcessId} logged in on: {_characterName}";
            }
        }

        #endregion
    }
}
