using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Client;
using Microsoft.Xrm.Tooling.Connector;
using MsCrmTools.SolutionComponentsMover.AppCode;
using MsCrmTools.SolutionComponentsMover.UserControls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Windows.Forms;
using XrmToolBox.Extensibility;

namespace MsCrmTools.SolutionComponentsMover
{
    public partial class MainControl
    {
        private enum BackupConnectionSlot { Source, Target }

        private IOrganizationService backupSource;
        private IOrganizationService backupTarget;
        private string backupSourceUrl;
        private string backupTargetUrl;
        private readonly Button backupReleaseButton = new Button { Text = "Search Release Solutions…", AutoSize = true };
        private readonly Button backupSourceButton = new Button { Text = "Select Source", AutoSize = true };
        private readonly Button backupTargetButton = new Button { Text = "Select Target", AutoSize = true };
        private readonly Button backupAnalyze = new Button { Text = "Analyze Components", AutoSize = true };
        private readonly Button backupBuild = new Button { Text = "Build Backup Solution", AutoSize = true };
        private readonly Button backupExport = new Button { Text = "Export Backup Solution", AutoSize = true };
        private readonly TextBox backupSummary = new TextBox
        {
            Dock = DockStyle.Top, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 80,
            Text = "Select the Source and Target connections."
        };
        private readonly ProgressBar backupProgress = new ProgressBar { Dock = DockStyle.Top, Height = 14 };
        private readonly ListView backupResults = new ListView
        {
            View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, GridLines = true
        };

        private Entity[] backupReleases = Array.Empty<Entity>();
        private BackupRelease selectedBackupRelease;
        private List<BackupComponent> backupRows;
        private Guid? builtBackupId;
        private BackupSolutionInfo builtBackup;

        private void InitializeBackupBuilder()
        {
            var page = new TabPage("Backup Builder");
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            actions.Controls.Add(backupSourceButton);
            actions.Controls.Add(backupTargetButton);
            actions.Controls.Add(backupReleaseButton);
            actions.Controls.Add(backupAnalyze);
            actions.Controls.Add(backupBuild);
            actions.Controls.Add(backupExport);

            backupResults.Columns.Add("Component Name", 200);
            backupResults.Columns.Add("Component Type", 125);
            backupResults.Columns.Add("Source ID", 240);
            backupResults.Columns.Add("Target ID", 240);
            backupResults.Columns.Add("Status", 105);
            backupResults.Columns.Add("Details", 380);
            layout.Controls.Add(actions, 0, 0);
            layout.Controls.Add(backupResults, 0, 1);
            layout.Controls.Add(backupProgress, 0, 2);
            layout.Controls.Add(backupSummary, 0, 3);
            page.Controls.Add(layout);
            workspace.Tabs.TabPages.Add(page);

            backupSourceButton.Click += (s, e) => SelectBackupConnection(BackupConnectionSlot.Source);
            backupTargetButton.Click += (s, e) => SelectBackupConnection(BackupConnectionSlot.Target);
            backupReleaseButton.Click += (s, e) => SearchBackupReleases();
            backupAnalyze.Click += (s, e) => AnalyzeBackup();
            backupBuild.Click += (s, e) => BuildBackup();
            backupExport.Click += (s, e) => ExportBackup();
            UpdateBackupActions();
        }

        private void SelectBackupConnection(BackupConnectionSlot slot)
        {
            if (batchBusy) return;
            OnConnectionRequested(this, new RequestConnectionEventArgs
            {
                Control = this,
                ActionName = "AdditionalOrganization",
                Parameter = slot
            });
        }

        private void SetBackupConnection(BackupConnectionSlot slot, IOrganizationService service, ConnectionDetail detail)
        {
            if (batchBusy || service == null || detail == null) return;
            if (slot == BackupConnectionSlot.Target)
            {
                backupTarget = service;
                backupTargetUrl = detail.WebApplicationUrl;
                backupTargetButton.Text = "Target · " + detail.ConnectionName;
                ClearBackupAnalysis();
                return;
            }

            backupSource = service;
            backupSourceUrl = detail.WebApplicationUrl;
            backupSourceButton.Text = "Source · " + detail.ConnectionName;
            backupReleases = Array.Empty<Entity>();
            selectedBackupRelease = null;
            backupReleaseButton.Text = "Search Release Solutions…";
            ClearBackupAnalysis();
            RunBackupWork("Loading Source solutions...", (worker, args) =>
            {
                args.Result = new SolutionManager(service).RetrieveSolutions()
                    .OrderBy(solution => solution.GetAttributeValue<string>("friendlyname")).ToArray();
            }, result =>
            {
                backupReleases = (Entity[])result;
                backupSummary.Text = backupReleases.Length == 0 ? "No visible Source solutions were returned." : "Search for the Release Solution.";
            });
        }

        private void SearchBackupReleases()
        {
            if (!backupReleaseButton.Enabled) return;

            using (var dialog = new Form
            {
                Text = "Search Release Solutions", StartPosition = FormStartPosition.CenterParent,
                Width = 900, Height = 520
            })
            {
                var picker = new SolutionPicker
                {
                    CanDisplayManagedSolutions = true, MultiSelect = false, Dock = DockStyle.Fill
                };
                picker.LoadSolutions(backupReleases);
                if (selectedBackupRelease != null)
                    picker.SelectSolutionsByIds(new[] { selectedBackupRelease.Id });

                var select = new Button { Text = "Select", AutoSize = true, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                var footer = new FlowLayoutPanel
                {
                    AutoSize = true, Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft
                };
                footer.Controls.Add(cancel);
                footer.Controls.Add(select);
                select.Enabled = picker.SelectedSolutions.Count == 1;
                picker.SelectionChanged += (s, e) => select.Enabled = picker.SelectedSolutions.Count == 1;
                picker.OnSolutionSelected += (s, e) => select.PerformClick();
                dialog.Controls.Add(picker);
                dialog.Controls.Add(footer);
                dialog.AcceptButton = select;
                dialog.CancelButton = cancel;

                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var solution = picker.SelectedSolutions.Single();
                if (solution.Id == selectedBackupRelease?.Id) return;

                selectedBackupRelease = new BackupRelease(solution);
                backupReleaseButton.Text = "Release Solution · " + selectedBackupRelease.DisplayName;
                ClearBackupAnalysis();
            }
        }

        private void ClearBackupAnalysis(bool resetExport = true)
        {
            if (resetExport)
            {
                builtBackupId = null;
                builtBackup = null;
            }
            backupRows = null;
            backupResults.Items.Clear();
            backupProgress.Value = 0;
            backupSummary.Text = "Select Source, Target, and a Release Solution, then analyze components.";
            UpdateBackupActions();
        }

        private void UpdateBackupActions()
        {
            backupReleaseButton.Enabled = !batchBusy && backupReleases.Length > 0;
            backupSourceButton.Enabled = backupTargetButton.Enabled = !batchBusy;
            backupAnalyze.Enabled = !batchBusy && backupSource != null && backupTarget != null && selectedBackupRelease != null;
            backupExport.Enabled = !batchBusy && builtBackupId.HasValue;
            backupBuild.Enabled = backupAnalyze.Enabled && backupRows != null && backupRows.Any(row => row.Status == BackupStatus.Found);
        }

        private BackupBuilder CreateBackupBuilder()
        {
            return new BackupBuilder(backupSource, backupTarget, GetBackupServiceEndpoint,
                backupSourceUrl, backupTargetUrl, message => LogInfo("{0}", message));
        }

        private static Uri GetBackupServiceEndpoint(IOrganizationService service)
        {
            if (service is CrmServiceClient client)
                return client.OrganizationWebProxyClient?.Endpoint?.Address?.Uri
                    ?? client.OrganizationServiceProxy?.ServiceConfiguration?.CurrentServiceEndpoint?.Address?.Uri;
            if (service is OrganizationServiceProxy proxy)
                return proxy.ServiceConfiguration?.CurrentServiceEndpoint?.Address?.Uri;
            if (service is Microsoft.Xrm.Sdk.WebServiceClient.OrganizationWebProxyClient webProxy)
                return webProxy.Endpoint?.Address?.Uri;
            return null;
        }

        private void AnalyzeBackup()
        {
            if (!backupAnalyze.Enabled) return;
            var release = selectedBackupRelease;
            var builder = CreateBackupBuilder();
            ClearBackupAnalysis(false);
            RunBackupWork("Analyzing components...", (worker, args) =>
            {
                args.Result = builder.Analyze(release.Id, (percent, message) => worker.ReportProgress(percent, message));
            }, result =>
            {
                backupRows = (List<BackupComponent>)result;
                ShowBackupResults("Analysis complete.", backupRows.Count(row => row.Status == BackupStatus.Found));
            });
        }

        private void BuildBackup()
        {
            if (!backupBuild.Enabled) return;
            var release = selectedBackupRelease;
            var rows = backupRows;
            var backup = new BackupSolutionInfo(release.Name, release.UniqueName, DateTime.Today);
            var matched = rows.Count(row => row.Status == BackupStatus.Found);
            var confirmation = $"{backup.DisplayName} ({backup.UniqueName})\n{backupTargetButton.Text}\n{backupTargetUrl}\n\n"
                + FormatBackupCounts(rows, matched) + "\n\nCreate this unmanaged backup solution with the matched Target components?";
            if (MessageBox.Show(this, confirmation, "Build Backup Solution", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            var builder = CreateBackupBuilder();
            RunBackupWork("Verifying the analysis before creating the backup...", (worker, args) =>
            {
                args.Result = builder.Build(release.Id, backup, rows, (percent, message) => worker.ReportProgress(percent, message));
            }, result =>
            {
                var added = rows.Count(row => row.Status == BackupStatus.Added);
                if (added > 0)
                {
                    builtBackupId = (Guid)result;
                    builtBackup = backup;
                }
                var failed = rows.Count(row => row.Status == BackupStatus.Failed);
                var outcome = added == 0 ? "Failed" : failed > 0 ? "Partially completed"
                    : added == rows.Count ? "Completed successfully" : "Completed with warnings";
                ShowBackupResults($"{outcome}\r\n{backup.DisplayName} ({backup.UniqueName})\r\nSolution ID {(Guid)result:D}", matched);
            });
        }

        private void ExportBackup()
        {
            if (!backupExport.Enabled) return;
            var backup = builtBackup;
            var id = builtBackupId.Value;
            var builder = CreateBackupBuilder();
            using (var dialog = new SaveFileDialog
            {
                Title = "Export Backup Solution",
                Filter = "Solution ZIP (*.zip)|*.zip",
                FileName = $"{backup.UniqueName}_{backup.Version}.zip",
                DefaultExt = "zip",
                OverwritePrompt = true
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var path = dialog.FileName;
                var summary = backupSummary.Text;
                RunBackupWork("Exporting the unmanaged backup solution from Target...", (worker, args) =>
                {
                    var bytes = builder.Export(id, backup.UniqueName);
                    var temporaryPath = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        File.WriteAllBytes(temporaryPath, bytes);
                        if (File.Exists(path))
                            File.Replace(temporaryPath, path, null);
                        else
                            File.Move(temporaryPath, path);
                    }
                    finally
                    {
                        if (File.Exists(temporaryPath))
                            File.Delete(temporaryPath);
                    }
                }, result =>
                {
                    backupProgress.Value = 100;
                    backupSummary.Text = summary + "\r\nExported to " + path;
                }, error => backupSummary.Text = summary + "\r\nExport failed. " + error.Message);
            }
        }

        private void RunBackupWork(string message, Action<BackgroundWorker, DoWorkEventArgs> work, Action<object> complete, Action<Exception> failure = null)
        {
            backupProgress.Value = 0;
            backupSummary.Text = message;
            SetBatchBusy(true);
            WorkAsync(new WorkAsyncInfo
            {
                Message = message,
                Work = (worker, args) => work(worker, args),
                ProgressChanged = args =>
                {
                    backupProgress.Value = args.ProgressPercentage;
                    backupSummary.Text = (string)args.UserState;
                    SetWorkingMessage(backupSummary.Text);
                },
                PostWorkCallBack = args =>
                {
                    try
                    {
                        if (args.Error == null) complete(args.Result);
                        else if (failure != null) failure(args.Error);
                        else backupSummary.Text = "Failed\r\n" + args.Error.Message;
                    }
                    finally
                    {
                        SetBatchBusy(false);
                    }
                }
            });
        }

        private void ShowBackupResults(string heading, int matched)
        {
            backupResults.BeginUpdate();
            try
            {
                backupResults.Items.Clear();
                foreach (var row in backupRows)
                    backupResults.Items.Add(new ListViewItem(new[]
                    {
                        row.Name ?? "(name unavailable)", row.TypeName ?? (row.Type == 10 ? "Relationship" : PreviewNames.GetTypeName(row.Type)), row.SourceId.ToString("D"),
                        row.TargetId?.ToString("D") ?? "", row.Status.ToString(), row.Details
                    }));
            }
            finally
            {
                backupResults.EndUpdate();
            }
            backupProgress.Value = 100;
            backupSummary.Text = heading + "\r\n" + FormatBackupCounts(backupRows, matched);
        }

        private static string FormatBackupCounts(List<BackupComponent> rows, int matched)
        {
            var counts = rows.ToLookup(row => row.Status);
            return $"Total {rows.Count}  |  Matched {matched}  |  Missing {counts[BackupStatus.Missing].Count()}  |  "
                + $"Ambiguous {counts[BackupStatus.Ambiguous].Count()}  |  Unsupported {counts[BackupStatus.Unsupported].Count()}  |  "
                + $"Added {counts[BackupStatus.Added].Count()}  |  Failed {counts[BackupStatus.Failed].Count()}";
        }

        private sealed class BackupRelease
        {
            public Guid Id { get; }
            public string Name { get; }
            public string UniqueName { get; }
            public string DisplayName => $"{Name} ({UniqueName})";

            public BackupRelease(Entity solution)
            {
                Id = solution.Id;
                Name = solution.GetAttributeValue<string>("friendlyname");
                UniqueName = solution.GetAttributeValue<string>("uniquename");
            }
        }
    }
}
