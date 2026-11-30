using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using MsCrmTools.SolutionComponentsMover.AppCode;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Forms;
using XrmToolBox.Extensibility;
using Label = System.Windows.Forms.Label;

namespace MsCrmTools.SolutionComponentsMover
{
    public partial class MainControl
    {
        private enum BackupConnectionSlot { Stage, Prod }

        private IOrganizationService backupStage;
        private IOrganizationService backupProd;
        private string backupProdUrl;
        private readonly ComboBox backupRelease = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        private readonly Button backupStageButton = new Button { Text = "Select STAGE", AutoSize = true };
        private readonly Button backupProdButton = new Button { Text = "Select PROD", AutoSize = true };
        private readonly Button backupAnalyze = new Button { Text = "Analyze Components", AutoSize = true };
        private readonly Button backupBuild = new Button { Text = "Build Backup Solution", AutoSize = true };
        private readonly TextBox backupSummary = new TextBox
        {
            Dock = DockStyle.Top, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 80,
            Text = "Select the STAGE and PROD connections."
        };
        private readonly ProgressBar backupProgress = new ProgressBar { Dock = DockStyle.Top, Height = 14 };
        private readonly ListView backupResults = new ListView
        {
            View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, GridLines = true
        };

        private List<BackupComponent> backupRows;

        private void InitializeBackupBuilder()
        {
            var page = new TabPage("Backup Builder");
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            actions.Controls.Add(backupStageButton);
            actions.Controls.Add(backupProdButton);
            actions.Controls.Add(new Label { Text = "STAGE Release Solution", AutoSize = true, Margin = new Padding(8, 8, 3, 0) });
            actions.Controls.Add(backupRelease);
            actions.Controls.Add(backupAnalyze);
            actions.Controls.Add(backupBuild);
            backupRelease.DisplayMember = nameof(BackupRelease.DisplayName);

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

            backupStageButton.Click += (s, e) => SelectBackupConnection(BackupConnectionSlot.Stage);
            backupProdButton.Click += (s, e) => SelectBackupConnection(BackupConnectionSlot.Prod);
            backupRelease.SelectedIndexChanged += (s, e) => ClearBackupAnalysis();
            backupAnalyze.Click += (s, e) => AnalyzeBackup();
            backupBuild.Click += (s, e) => BuildBackup();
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
            if (slot == BackupConnectionSlot.Prod)
            {
                backupProd = service;
                backupProdUrl = detail.WebApplicationUrl;
                backupProdButton.Text = "PROD · " + detail.ConnectionName;
                ClearBackupAnalysis();
                return;
            }

            backupStage = service;
            backupStageButton.Text = "STAGE · " + detail.ConnectionName;
            backupRelease.Items.Clear();
            ClearBackupAnalysis();
            RunBackupWork("Loading STAGE solutions...", (worker, args) =>
            {
                args.Result = new SolutionManager(service).RetrieveSolutions()
                    .Select(solution => new BackupRelease(solution)).OrderBy(solution => solution.DisplayName).ToArray();
            }, result =>
            {
                backupRelease.Items.AddRange((BackupRelease[])result);
                backupSummary.Text = backupRelease.Items.Count == 0 ? "No visible STAGE solutions were returned." : "Select the STAGE Release Solution.";
            });
        }

        private void ClearBackupAnalysis()
        {
            backupRows = null;
            backupResults.Items.Clear();
            backupProgress.Value = 0;
            backupSummary.Text = "Select STAGE, PROD, and a STAGE Release Solution, then analyze components.";
            UpdateBackupActions();
        }

        private void UpdateBackupActions()
        {
            backupRelease.Enabled = !batchBusy && backupRelease.Items.Count > 0;
            backupStageButton.Enabled = backupProdButton.Enabled = !batchBusy;
            backupAnalyze.Enabled = !batchBusy && backupStage != null && backupProd != null && backupRelease.SelectedItem != null;
            backupBuild.Enabled = backupAnalyze.Enabled && backupRows != null && backupRows.Any(row => row.Status == BackupStatus.Found);
        }

        private void AnalyzeBackup()
        {
            if (!backupAnalyze.Enabled) return;
            var release = (BackupRelease)backupRelease.SelectedItem;
            var builder = new BackupBuilder(backupStage, backupProd);
            ClearBackupAnalysis();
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
            var release = (BackupRelease)backupRelease.SelectedItem;
            var rows = backupRows;
            var backup = new BackupSolutionInfo(release.Name, release.UniqueName, DateTime.Today);
            var matched = rows.Count(row => row.Status == BackupStatus.Found);
            var confirmation = $"{backup.DisplayName} ({backup.UniqueName})\n{backupProdButton.Text}\n{backupProdUrl}\n\n"
                + FormatBackupCounts(rows, matched) + "\n\nCreate this unmanaged backup solution with the matched PROD components?";
            if (MessageBox.Show(this, confirmation, "Build Backup Solution", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            var builder = new BackupBuilder(backupStage, backupProd);
            RunBackupWork("Verifying the analysis before creating the backup...", (worker, args) =>
            {
                args.Result = builder.Build(release.Id, backup, rows, (percent, message) => worker.ReportProgress(percent, message));
            }, result =>
            {
                var added = rows.Count(row => row.Status == BackupStatus.Added);
                var failed = rows.Count(row => row.Status == BackupStatus.Failed);
                var outcome = added == 0 ? "Failed" : failed > 0 ? "Partially completed"
                    : added == rows.Count ? "Completed successfully" : "Completed with warnings";
                ShowBackupResults($"{outcome}\r\n{backup.DisplayName} ({backup.UniqueName})\r\nSolution ID {(Guid)result:D}", matched);
            });
        }

        private void RunBackupWork(string message, Action<BackgroundWorker, DoWorkEventArgs> work, Action<object> complete)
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
