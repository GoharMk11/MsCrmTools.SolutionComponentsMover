using McTools.Xrm.Connection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using MsCrmTools.SolutionComponentsMover.AppCode;
using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using XrmToolBox.Extensibility;
using Label = System.Windows.Forms.Label;

namespace MsCrmTools.SolutionComponentsMover
{
    public partial class MainControl
    {
        private enum DeployConnectionSlot { Stage }

        private RunReport preparedRelease;
        private IOrganizationService deployStageService;
        private string deployStageUrl;
        private string deployStageName;
        private readonly Label deployReleaseLabel = new Label { AutoSize = true };
        private readonly Label deploySourceLabel = new Label { AutoSize = true };
        private readonly Label deployStatus = new Label { AutoSize = true, MaximumSize = new System.Drawing.Size(850, 0) };
        private readonly Button deployExport = new Button { Text = "Export ZIP…", AutoSize = true };
        private readonly Button deploySelectStage = new Button { Text = "Select Stage connection…", AutoSize = true };
        private readonly Button deployImport = new Button { Text = "Export from Test and import to Stage…", AutoSize = true };

        private void InitializeDeployPage()
        {
            var page = new TabPage("Deploy");
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(16)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.Controls.Add(deployReleaseLabel);
            layout.Controls.Add(DeployGroup("Export solution", deployExport));
            layout.Controls.Add(DeployGroup("Deploy from Test to Stage", deploySourceLabel, deploySelectStage, deployImport));
            layout.Controls.Add(deployStatus);
            page.AutoScroll = true;
            page.Controls.Add(layout);
            workspace.Tabs.TabPages.Add(page);

            deployExport.Click += (s, e) => ExportPreparedRelease();
            deploySelectStage.Click += (s, e) => OnConnectionRequested(this, new RequestConnectionEventArgs
            {
                Control = this, ActionName = "AdditionalOrganization", Parameter = DeployConnectionSlot.Stage
            });
            deployImport.Click += (s, e) => DeployPreparedRelease();
        }

        private static GroupBox DeployGroup(string title, params Control[] controls)
        {
            var group = new GroupBox { Text = title, Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 20, 8, 8) };
            var content = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false
            };
            content.Controls.AddRange(controls);
            group.Controls.Add(content);
            return group;
        }

        private void SetDeployStageConnection(IOrganizationService service, ConnectionDetail detail)
        {
            if (batchBusy || service == null || detail == null) return;
            if (!IsDeploymentRole(detail.WebApplicationUrl, "stage"))
            {
                deployStageService = null;
                deployStageUrl = null;
                deployStageName = null;
                deploySelectStage.Text = "Select Stage connection…";
                deployStatus.Text = "Select a Stage connection with a Stage or Staging URL.";
                UpdateDeployActions();
                return;
            }
            deployStageService = service;
            deployStageUrl = detail.WebApplicationUrl;
            deployStageName = detail.ConnectionName;
            deploySelectStage.Text = "Stage · " + deployStageName;
            deployStatus.Text = "";
            UpdateDeployActions();
        }

        private static bool IsDeploymentRole(string value, string role)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)) return false;
            var marker = role == "stage" ? "stag(?:e|ing)" : "test";
            return Regex.IsMatch(url.Host.Split('.')[0] + url.AbsolutePath, @"(?:^|[./_-])" + marker + @"(?:$|[./_-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private void UpdateDeployActions()
        {
            var sourceReady = preparedRelease != null && Service != null
                && string.Equals(preparedRelease.EnvironmentUrl, ConnectionDetail?.WebApplicationUrl, StringComparison.Ordinal);
            var testReady = sourceReady && IsDeploymentRole(preparedRelease.EnvironmentUrl, "test");
            deployReleaseLabel.Text = sourceReady ? $"Release solution: {preparedRelease.Target.Name} ({preparedRelease.Target.UniqueName})"
                : "Complete a successful Copy components run to prepare a release solution.";
            deploySourceLabel.Text = sourceReady ? "Source connection: " + preparedRelease.EnvironmentUrl
                : "Source connection: available after Copy components.";
            if (sourceReady && !testReady) deploySourceLabel.Text += " (Test URL required for deployment)";
            deployExport.Enabled = !batchBusy && sourceReady;
            deploySelectStage.Enabled = !batchBusy;
            deployImport.Enabled = !batchBusy && testReady && deployStageService != null;
        }

        private void ExportPreparedRelease()
        {
            if (!deployExport.Enabled) return;
            var release = preparedRelease;
            var source = Service;
            using (var dialog = new SaveFileDialog
            {
                Title = "Export Release Solution", Filter = "Solution ZIP (*.zip)|*.zip",
                FileName = release.Target.UniqueName + ".zip", DefaultExt = "zip", OverwritePrompt = true
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var path = dialog.FileName;
                RunDeployWork("Exporting the unmanaged release solution…", () =>
                {
                    var bytes = BackupBuilder.ExportUnmanaged(source, release.Target.Id, release.Target.UniqueName);
                    WriteSolutionZip(path, bytes);
                    return "Exported to " + path;
                });
            }
        }

        private void DeployPreparedRelease()
        {
            if (!deployImport.Enabled) return;
            var release = preparedRelease;
            var source = Service;
            var stage = deployStageService;
            var stageUrl = deployStageUrl;
            var confirmation = $"Solution: {release.Target.Name} ({release.Target.UniqueName})\n\n"
                + $"From Test: {release.EnvironmentUrl}\nTo Stage: {deployStageName}\n{stageUrl}\n\n"
                + "Export the unmanaged solution from Test, import it into Stage, and publish all pending customizations in Stage?";
            if (MessageBox.Show(this, confirmation, "Confirm Test → Stage deployment", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            RunDeployWork("Exporting, importing, and publishing on Stage…", () =>
            {
                var verifier = new BackupBuilder(source, stage, GetBackupServiceEndpoint,
                    release.EnvironmentUrl, stageUrl, message => LogInfo("{0}", message));
                verifier.VerifyOrganizations();
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SolutionComponentsMover", "Deployments");
                Directory.CreateDirectory(directory);
                var jobId = Guid.NewGuid();
                var path = Path.Combine(directory, $"{release.Target.UniqueName}_{DateTime.Now:yyyyMMdd_HHmmss}_{jobId:N}.zip");
                var bytes = BackupBuilder.ExportUnmanaged(source, release.Target.Id, release.Target.UniqueName);
                WriteSolutionZip(path, bytes);
                try
                {
                    stage.Execute(new ImportSolutionRequest
                    {
                        CustomizationFile = bytes,
                        ImportJobId = jobId,
                        OverwriteUnmanagedCustomizations = false,
                        PublishWorkflows = false
                    });
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Stage import did not complete successfully. Check import job {jobId:D} before retrying. ZIP retained at {path}. {error.Message}", error);
                }
                try
                {
                    stage.Execute(new PublishAllXmlRequest());
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Stage import succeeded, but publishing could not be confirmed. Check publishing in Stage without repeating the import. Import job: {jobId:D}. ZIP: {path}. {error.Message}", error);
                }
                return $"Imported and published on Stage. Import job: {jobId:D}. ZIP: {path}";
            });
        }

        private void RunDeployWork(string message, Func<string> work)
        {
            deployStatus.Text = message;
            SetBatchBusy(true);
            WorkAsync(new WorkAsyncInfo
            {
                Message = message,
                Work = (worker, args) => args.Result = work(),
                PostWorkCallBack = args =>
                {
                    if (IsDisposed || Disposing) return;
                    deployStatus.Text = args.Error == null ? (string)args.Result : args.Error.Message;
                    SetBatchBusy(false);
                }
            });
        }
    }
}
