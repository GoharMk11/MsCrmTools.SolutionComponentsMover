using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Organization;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MsCrmTools.SolutionComponentsMover.AppCode
{
    internal enum BackupStatus
    {
        Found, Missing, Ambiguous, Unsupported, Added, Failed
    }

    internal sealed class BackupComponent
    {
        public string Name;
        public int Type;
        public string TypeName;
        public int? RootBehavior;
        public Guid SourceId;
        public Guid? TargetId;
        public BackupStatus Status;
        public string Details;
    }

    internal sealed class BackupSolutionInfo
    {
        public string ReleaseDisplayName { get; }
        public string DisplayName { get; }
        public string UniqueName { get; }
        public string Version { get; }

        public BackupSolutionInfo(string releaseDisplayName, string releaseUniqueName, DateTime date)
        {
            if (string.IsNullOrWhiteSpace(releaseDisplayName) || string.IsNullOrWhiteSpace(releaseUniqueName))
                throw new InvalidOperationException("The Source release display name or unique name is missing.");

            ReleaseDisplayName = releaseDisplayName;
            DisplayName = "backup_" + releaseDisplayName;
            UniqueName = "backup_" + releaseUniqueName;
            Version = date.ToString("yyyy.MM.dd", System.Globalization.CultureInfo.InvariantCulture) + ".1";
        }
    }

    internal sealed class BackupBuilder
    {
        private static readonly Dictionary<int, string[]> RecordKeys = new Dictionary<int, string[]>
        {
            { 26, new[] { "savedquery", "name", "returnedtypecode", "querytype" } },
            { 29, new[] { "workflow", "name", "primaryentity", "category", "type" } },
            { 60, new[] { "systemform", "name", "objecttypecode", "type" } },
            { 61, new[] { "webresource", "name" } },
            { 80, new[] { "appmodule", "uniquename" } },
            { 91, new[] { "pluginassembly", "name", "culture", "publickeytoken" } }
        };

        private readonly IOrganizationService stage;
        private readonly IOrganizationService prod;

        private readonly Func<IOrganizationService, Uri> getServiceEndpoint;
        private readonly string sourceProfileUrl;
        private readonly string targetProfileUrl;
        private readonly Action<string> log;

        public BackupBuilder(IOrganizationService stage, IOrganizationService prod,
            Func<IOrganizationService, Uri> getServiceEndpoint, string sourceProfileUrl, string targetProfileUrl,
            Action<string> log)
        {
            this.stage = stage;
            this.prod = prod;
            this.getServiceEndpoint = getServiceEndpoint;
            this.sourceProfileUrl = sourceProfileUrl;
            this.targetProfileUrl = targetProfileUrl;
            this.log = log;
        }

        internal void VerifyOrganizations()
        {
            var source = ResolveOrganization(stage, sourceProfileUrl, "Source");
            var target = ResolveOrganization(prod, targetProfileUrl, "Target");
            if (ReferenceEquals(stage, prod))
                throw new InvalidOperationException("Source and Target use the same CRM service instance. Select separate connections.");
            if (source.Overlaps(target))
                throw new InvalidOperationException("Source and Target resolve to the same CRM environment or a known URL alias. Select separate environments.");
        }

        private HashSet<string> ResolveOrganization(IOrganizationService service, string profileUrl, string role)
        {
            try
            {
                var identity = (WhoAmIResponse)service.Execute(new WhoAmIRequest());
                var endpoint = NormalizeEndpoint(getServiceEndpoint(service)?.AbsoluteUri);
                log($"{role} CRM endpoint: {endpoint}; OrganizationId: {identity.OrganizationId:D}");
                if (identity.OrganizationId == Guid.Empty)
                    throw new InvalidOperationException("CRM did not return an OrganizationId.");

                var response = (RetrieveCurrentOrganizationResponse)service.Execute(new RetrieveCurrentOrganizationRequest());
                var detail = response.Detail;
                if (detail == null || detail.OrganizationId != identity.OrganizationId || detail.Endpoints == null)
                    throw new InvalidOperationException("The connected CRM did not return matching organization endpoint information.");

                var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in detail.Endpoints)
                    if (pair.Key == EndpointType.OrganizationService || pair.Key == EndpointType.WebApplication)
                        published.Add(NormalizeEndpoint(pair.Value));

                if (published.Count == 0)
                    throw new InvalidOperationException("The connected CRM did not publish any organization endpoints.");
                published.Add(endpoint);
                if (!published.Contains(NormalizeEndpoint(profileUrl)))
                    throw new InvalidOperationException("The selected connection URL does not match the live CRM endpoint or a published alias.");
                return published;
            }
            catch (Exception error)
            {
                var message = $"Could not verify the {role} CRM environment. {error.Message}";
                log(message);
                throw new InvalidOperationException(message, error);
            }
        }

        private static string NormalizeEndpoint(string value)
        {
            if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
                throw new InvalidOperationException("A valid HTTP or HTTPS organization endpoint URL is required.");

            if (uri.AbsolutePath.IndexOf("%2f", StringComparison.OrdinalIgnoreCase) >= 0
                || uri.AbsolutePath.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidOperationException("An organization endpoint URL contains an encoded path separator.");

            var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
            var servicePaths = new[] { "/XRMServices/2011/Organization.svc", "/XRMServices/2011/OrganizationData.svc" };
            foreach (var servicePath in servicePaths)
            {
                var index = path.IndexOf(servicePath, StringComparison.OrdinalIgnoreCase);
                if (index >= 0 && (index + servicePath.Length == path.Length || path[index + servicePath.Length] == '/'))
                {
                    path = path.Substring(0, index);
                    break;
                }
            }

            return new UriBuilder(uri.Scheme, uri.IdnHost.TrimEnd('.'), uri.IsDefaultPort ? -1 : uri.Port,
                path.TrimEnd('/').ToLowerInvariant()).Uri.AbsoluteUri.TrimEnd('/');
        }

        public List<BackupComponent> Analyze(Guid releaseId, Action<int, string> progress)
        {
            VerifyOrganizations();

            var components = new SolutionManager(stage).RetrieveComponentsFromSolutions(new List<Guid> { releaseId }, null, true);
            var types = components.Select(c => c.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0).ToList();
            var metadata = EntityFilters.Entity;
            if (types.Contains(2)) metadata |= EntityFilters.Attributes;
            if (types.Contains(10)) metadata |= EntityFilters.Relationships;

            var sourceKeys = new Dictionary<Tuple<int, Guid>, string>();
            var targetKeys = new Dictionary<Tuple<int, Guid>, string>();
            if (types.Any(IsEntityMetadata))
            {
                progress(0, "Reading Source and Target metadata...");
                sourceKeys = ReadMetadata(stage, metadata);
                targetKeys = ReadMetadata(prod, metadata);
            }

            var targetMatches = targetKeys.ToLookup(k => k.Key.Item1 + "|" + k.Value, k => k.Key.Item2,
                StringComparer.OrdinalIgnoreCase);
            ILookup<string, Guid> targetOptions = null;
            Dictionary<Guid, string> sourceOptions = null;
            if (types.Contains(9))
            {
                sourceOptions = ReadOptionSets(stage).ToDictionary(x => x.MetadataId.Value, x => x.Name);
                targetOptions = ReadOptionSets(prod).ToLookup(x => x.Name, x => x.MetadataId.Value, StringComparer.OrdinalIgnoreCase);
            }

            var results = new List<BackupComponent>();
            foreach (var component in components)
            {
                var row = new BackupComponent
                {
                    Type = component.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0,
                    TypeName = component.FormattedValues.TryGetValue("componenttype", out var label) ? label : null,
                    RootBehavior = component.GetAttributeValue<OptionSetValue>("rootcomponentbehavior")?.Value,
                    SourceId = component.GetAttributeValue<Guid>("objectid")
                };
                results.Add(row);
                try
                {
                    var key = Tuple.Create(row.Type, row.SourceId);
                    if (row.Type == 1 && row.RootBehavior != 0 && row.RootBehavior != 1 && row.RootBehavior != 2)
                    {
                        Unsupported(row, "Source did not return a recognized entity inclusion scope.");
                    }
                    else if (IsEntityMetadata(row.Type))
                    {
                        if (sourceKeys.TryGetValue(key, out row.Name))
                            Match(row, targetMatches[row.Type + "|" + row.Name]);
                        else
                            Unsupported(row, "Source metadata did not return a stable identifier.");
                    }
                    else if (row.Type == 9)
                    {
                        if (sourceOptions.TryGetValue(row.SourceId, out row.Name))
                            Match(row, targetOptions[row.Name]);
                        else
                            Unsupported(row, "Source did not return a named global option set.");
                    }
                    else if (RecordKeys.TryGetValue(row.Type, out var fields))
                    {
                        MatchRecord(row, fields);
                    }
                    else
                    {
                        Unsupported(row, "No cross-organization match rule is available for this component type.");
                    }
                }
                catch (Exception error)
                {
                    row.Status = BackupStatus.Failed;
                    row.Details = error.Message;
                }
                progress(results.Count * 100 / components.Count, $"Analyzed {results.Count} of {components.Count} components.");
            }

            foreach (var duplicate in results.Where(r => r.Status == BackupStatus.Found)
                .GroupBy(r => new { r.Type, r.TargetId }).Where(g => g.Select(r => r.SourceId).Distinct().Count() > 1))
            {
                foreach (var row in duplicate)
                {
                    row.TargetId = null;
                    row.Status = BackupStatus.Ambiguous;
                    row.Details = "Multiple Source components matched this Target component.";
                }
            }

            return results;
        }

        public Guid Build(Guid releaseId, BackupSolutionInfo backup, IReadOnlyList<BackupComponent> reviewed, Action<int, string> progress)
        {
            var current = Analyze(releaseId, (percent, message) => progress(percent / 3, message));
            if (!reviewed.Select(Identity).OrderBy(key => key, StringComparer.Ordinal)
                .SequenceEqual(current.Select(Identity).OrderBy(key => key, StringComparer.Ordinal)))
                throw new InvalidOperationException("Component analysis changed. Analyze the release again before building.");

            var found = reviewed.Where(row => row.Status == BackupStatus.Found)
                .OrderBy(row => row.Type).ToList();
            if (found.Count == 0)
                throw new InvalidOperationException("There are no matched components to back up.");

            var release = stage.Retrieve("solution", releaseId, new ColumnSet("uniquename", "friendlyname", "publisherid"));
            if (!string.Equals(backup.UniqueName, "backup_" + release.GetAttributeValue<string>("uniquename"), StringComparison.Ordinal)
                || !string.Equals(backup.ReleaseDisplayName, release.GetAttributeValue<string>("friendlyname"), StringComparison.Ordinal))
                throw new InvalidOperationException("The Source release name changed. Reselect the Source connection and reanalyze.");

            var publisher = release.GetAttributeValue<EntityReference>("publisherid");
            if (publisher == null)
                throw new InvalidOperationException("The Source release publisher is missing.");
            var publisherName = stage.Retrieve("publisher", publisher.Id, new ColumnSet("uniquename"))
                .GetAttributeValue<string>("uniquename");
            if (string.IsNullOrWhiteSpace(publisherName))
                throw new InvalidOperationException("The Source release publisher unique name is missing.");

            var publishers = new QueryExpression("publisher") { TopCount = 2, ColumnSet = new ColumnSet(false) };
            publishers.Criteria.AddCondition("uniquename", ConditionOperator.Equal, publisherName);
            var targetPublishers = prod.RetrieveMultiple(publishers).Entities;
            if (targetPublishers.Count == 0)
                throw new InvalidOperationException($"Publisher '{publisherName}' was not found in the target environment.");
            if (targetPublishers.Count > 1)
                throw new InvalidOperationException($"Publisher '{publisherName}' is ambiguous in the target environment.");

            var existing = new QueryExpression("solution") { TopCount = 1, ColumnSet = new ColumnSet(false) };
            existing.Criteria.AddCondition("uniquename", ConditionOperator.Equal, backup.UniqueName);
            var duplicateMessage = $"Backup solution '{backup.UniqueName}' already exists in the target environment.";
            if (prod.RetrieveMultiple(existing).Entities.Count > 0)
                throw new InvalidOperationException(duplicateMessage);

            var solution = new Entity("solution")
            {
                ["uniquename"] = backup.UniqueName,
                ["friendlyname"] = backup.DisplayName,
                ["description"] = $"Backup of {backup.ReleaseDisplayName} before PROD deployment",
                ["publisherid"] = targetPublishers[0].ToEntityReference(),
                ["version"] = backup.Version
            };
            progress(33, "Creating " + backup.UniqueName + " in Target...");
            Guid solutionId;
            try
            {
                solutionId = prod.Create(solution);
            }
            catch (System.ServiceModel.FaultException<OrganizationServiceFault> error) when
                (error.Detail?.ErrorCode == unchecked((int)0x80040237) && prod.RetrieveMultiple(existing).Entities.Count > 0)
            {
                throw new InvalidOperationException(duplicateMessage, error);
            }

            var index = 0;
            foreach (var group in found.GroupBy(row => new { row.Type, row.TargetId, row.RootBehavior }))
            {
                string errorMessage = null;
                try
                {
                    var request = new AddSolutionComponentRequest
                    {
                        ComponentId = group.Key.TargetId.Value,
                        ComponentType = group.Key.Type,
                        SolutionUniqueName = backup.UniqueName,
                        AddRequiredComponents = false
                    };
                    if (group.Key.Type == 1)
                        request.DoNotIncludeSubcomponents = group.Key.RootBehavior != 0;
                    prod.Execute(request);
                }
                catch (Exception error)
                {
                    errorMessage = error.Message;
                }
                foreach (var row in group)
                {
                    row.Status = errorMessage == null ? BackupStatus.Added : BackupStatus.Failed;
                    row.Details = errorMessage ?? "Added to " + backup.UniqueName + ".";
                    index++;
                }
                progress(33 + index * 67 / found.Count, $"Processed {index} of {found.Count} matched components in {backup.UniqueName}.");
            }
            return solutionId;
        }

        public byte[] Export(Guid solutionId, string uniqueName)
        {
            return ExportUnmanaged(prod, solutionId, uniqueName, true);
        }

        internal static byte[] ExportUnmanaged(IOrganizationService service, Guid solutionId, string uniqueName, bool backup = false)
        {
            var solution = service.Retrieve("solution", solutionId, new ColumnSet("uniquename", "ismanaged"));
            if (!string.Equals(solution.GetAttributeValue<string>("uniquename"), uniqueName, StringComparison.Ordinal)
                || solution.GetAttributeValue<bool>("ismanaged"))
                throw new InvalidOperationException(backup ? "The unmanaged backup solution could not be verified in Target."
                    : "The unmanaged solution could not be verified in the export environment.");

            var response = (ExportSolutionResponse)service.Execute(new ExportSolutionRequest
            {
                SolutionName = uniqueName,
                Managed = false
            });
            var bytes = response.ExportSolutionFile;
            if (bytes == null || bytes.Length == 0)
                throw new InvalidOperationException(backup ? "Target returned an empty solution export."
                    : "CRM returned an empty solution export.");

            return bytes;
        }

        private static string Identity(BackupComponent row)
        {
            return $"{row.Type}|{row.SourceId:D}|{row.TargetId:D}|{row.Status}|{row.RootBehavior}|{row.Name}";
        }

        private static bool IsEntityMetadata(int type)
        {
            return type == 1 || type == 2 || type == 10;
        }

        private static Dictionary<Tuple<int, Guid>, string> ReadMetadata(IOrganizationService service, EntityFilters filters)
        {
            var response = (RetrieveAllEntitiesResponse)service.Execute(new RetrieveAllEntitiesRequest
            {
                EntityFilters = filters,
                RetrieveAsIfPublished = true
            });
            var keys = new Dictionary<Tuple<int, Guid>, string>();
            foreach (var entity in response.EntityMetadata)
            {
                AddMetadataKey(keys, 1, entity.MetadataId, entity.LogicalName);
                foreach (var attribute in entity.Attributes ?? Array.Empty<AttributeMetadata>())
                    if (!string.IsNullOrWhiteSpace(attribute.LogicalName))
                        AddMetadataKey(keys, 2, attribute.MetadataId, entity.LogicalName + "." + attribute.LogicalName);
                foreach (var relationship in entity.OneToManyRelationships ?? Array.Empty<OneToManyRelationshipMetadata>())
                {
                    AddMetadataKey(keys, 10, relationship.MetadataId, relationship.SchemaName);
                }
                foreach (var relationship in entity.ManyToManyRelationships ?? Array.Empty<ManyToManyRelationshipMetadata>())
                {
                    AddMetadataKey(keys, 10, relationship.MetadataId, relationship.SchemaName);
                }
            }
            return keys;
        }

        private static void AddMetadataKey(Dictionary<Tuple<int, Guid>, string> keys, int type, Guid? id, string name)
        {
            if (id.HasValue && id.Value != Guid.Empty && !string.IsNullOrWhiteSpace(name))
                keys[Tuple.Create(type, id.Value)] = name;
        }

        private static IEnumerable<OptionSetMetadataBase> ReadOptionSets(IOrganizationService service)
        {
            return ((RetrieveAllOptionSetsResponse)service.Execute(new RetrieveAllOptionSetsRequest
            {
                RetrieveAsIfPublished = true
            })).OptionSetMetadata.Where(x => x.MetadataId.HasValue && !string.IsNullOrWhiteSpace(x.Name));
        }

        private void MatchRecord(BackupComponent row, string[] fields)
        {
            var columns = fields.Skip(1).ToArray();
            var source = stage.Retrieve(fields[0], row.SourceId, new ColumnSet(columns));
            row.Name = source.GetAttributeValue<string>(columns[0]);
            if (string.IsNullOrWhiteSpace(row.Name)
                || (row.Type == 29 && source.GetAttributeValue<OptionSetValue>("type")?.Value != 1))
            {
                Unsupported(row, "Source did not return a supported component identity.");
                return;
            }

            var query = new QueryExpression(fields[0]) { ColumnSet = new ColumnSet(false), TopCount = 2 };
            foreach (var column in columns)
            {
                var value = source.GetAttributeValue<object>(column);
                if (value is OptionSetValue option)
                    value = option.Value;
                if (value == null)
                    query.Criteria.AddCondition(column, ConditionOperator.Null);
                else
                    query.Criteria.AddCondition(column, ConditionOperator.Equal, value);
            }
            Match(row, prod.RetrieveMultiple(query).Entities.Select(e => e.Id));
        }

        private static void Match(BackupComponent row, IEnumerable<Guid> candidates)
        {
            var matches = candidates.Distinct().Take(2).ToList();
            if (matches.Count == 1)
            {
                row.TargetId = matches[0];
                row.Status = BackupStatus.Found;
                row.Details = "Matched component identity in Target.";
            }
            else if (matches.Count == 0)
            {
                row.Status = BackupStatus.Missing;
                row.Details = "No component with the same identity exists in Target.";
            }
            else
            {
                row.Status = BackupStatus.Ambiguous;
                row.Details = "Multiple Target components have the same identity.";
            }
        }

        private static void Unsupported(BackupComponent row, string details)
        {
            row.Status = BackupStatus.Unsupported;
            row.Details = details;
        }
    }
}
