using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Organization;
using MsCrmTools.SolutionComponentsMover.AppCode;
using System;
using System.Collections.Generic;
using System.Linq;

internal static class BackupTests
{
    private static readonly Action<int, string> IgnoreProgress = (percent, message) => { };

    public static void Run(Action<bool, string> check)
    {
        var releaseCrm = new BackupCrm();
        var date = new DateTime(2026, 12, 1);
        check(ReleaseName.Prefixes.SequenceEqual(new[] { "Client", "Loan", "NPA", "DynamicsPlatform" }), "release offers the four agreed prefixes");
        var newRelease = ReleaseName.Parse("Client", "52.0", date);
        check(newRelease.DisplayName == "Client_v4.52.0" && newRelease.UniqueName == "Client_v4_52_0" &&
            newRelease.Version == "2026.12.01.1" && ReleaseName.Parse("Client", "52", date) == null &&
            ReleaseName.Parse("Unknown", "52.0", date) == null, "release naming validates the suffix and uses a date-based CRM version");
        var releases = new SolutionManager(releaseCrm);
        ExpectFailure(() => releases.CreateRelease(newRelease),
            "Publisher 'Ameriabank' was not found in the connected organization.", check);
        var releasePublisher = releaseCrm.Add("publisher", "uniquename", "abk", "friendlyname", "Ameriabank");
        var duplicatePublisher = releaseCrm.Add("publisher", "uniquename", "Ameriabank");
        ExpectFailure(() => releases.CreateRelease(newRelease),
            "More than one publisher matches 'Ameriabank' in the connected organization.", check);
        releaseCrm.Records.Remove(duplicatePublisher);
        var createdRelease = releases.CreateRelease(newRelease);
        check(createdRelease.GetAttributeValue<EntityReference>("publisherid").Id == releasePublisher.Id &&
            !createdRelease.GetAttributeValue<bool>("ismanaged"), "release is created unmanaged with the Ameriabank publisher");
        ExpectFailure(() => releases.CreateRelease(newRelease), "Solution 'Client_v4_52_0' already exists.", check);

        var stage = new BackupCrm { Url = "https://source.example/Stage" };
        var prod = new BackupCrm { Url = "https://target.example/Prod", OrganizationId = stage.OrganizationId };
        var identityLog = new List<string>();
        BackupBuilder CreateBuilder(BackupCrm source, BackupCrm target, string sourceProfile, string targetProfile) =>
            new BackupBuilder(source, target, service =>
            {
                var crm = (BackupCrm)service;
                return crm.ServiceEndpoint == null ? null : new Uri(crm.ServiceEndpoint);
            }, sourceProfile, targetProfile, identityLog.Add);
        stage.ServiceEndpoint = "https://SOURCE.example:443/Stage/XRMServices/2011/Organization.svc/web?test=1";
        prod.ServiceEndpoint = "https://TARGET.example/Prod/XRMServices/2011/Organization.svc";
        var builder = CreateBuilder(stage, prod, "https://source.example/STAGE/", prod.Url);
        var release = stage.Add("solution", "friendlyname", "client_v4.52", "uniquename", "client_v4_52");
        var sourcePublisher = stage.Add("publisher", "uniquename", "client");
        var targetPublisher = prod.Add("publisher", "uniquename", "client");
        release["publisherid"] = sourcePublisher.ToEntityReference();

        var sourceEntity = new EntityMetadata { MetadataId = Guid.NewGuid(), LogicalName = "client_table" };
        var targetEntity = new EntityMetadata { MetadataId = Guid.NewGuid(), LogicalName = "client_table" };
        stage.Metadata.Add(sourceEntity);
        prod.Metadata.Add(targetEntity);
        stage.Component(release, sourceEntity.MetadataId.Value, 1, 1);
        var sourceField = new StringAttributeMetadata { MetadataId = Guid.NewGuid(), LogicalName = "client_value" };
        var targetField = new StringAttributeMetadata { MetadataId = Guid.NewGuid(), LogicalName = "client_value" };
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Attributes))
            .SetValue(sourceEntity, new AttributeMetadata[] { sourceField });
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Attributes))
            .SetValue(targetEntity, new AttributeMetadata[] { targetField });
        stage.Component(release, sourceField.MetadataId.Value, 2);
        var first = stage.Add("webresource", "name", "client_/first.js").Id;
        var second = stage.Add("webresource", "name", "client_/second.js").Id;
        var missing = stage.Add("webresource", "name", "client_/missing.js").Id;
        var ambiguous = stage.Add("webresource", "name", "client_/duplicate.js").Id;
        stage.Component(release, first, 61);
        stage.Component(release, second, 61);
        stage.Component(release, missing, 61);
        stage.Component(release, ambiguous, 61);
        stage.Component(release, Guid.NewGuid(), 999);
        prod.Add("webresource", "name", "client_/different.js").Id = missing;
        var firstProd = prod.Add("webresource", "name", "client_/first.js").Id;
        var secondProd = prod.Add("webresource", "name", "client_/second.js").Id;
        prod.Add("webresource", "name", "client_/duplicate.js");
        prod.Add("webresource", "name", "client_/duplicate.js");

        var names = new BackupSolutionInfo("client_v4.52", "client_v4_52", new DateTime(2026, 11, 30));
        check(names.DisplayName == "backup_client_v4.52" && names.UniqueName == "backup_client_v4_52"
            && names.Version == "2026.11.30.1", "backup builds the specified display name, unique name and version");
        var rows = builder.Analyze(release.Id, IgnoreProgress);
        check(rows.Count == 7 && rows.Count(row => row.Status == BackupStatus.Found) == 4, "backup analyzes every source component");
        check(rows.Single(row => row.SourceId == first).TargetId == firstProd &&
            rows.Single(row => row.Type == 1).TargetId == targetEntity.MetadataId, "backup matches distinct PROD IDs by identity");
        check(rows.Single(row => row.SourceId == missing).Status == BackupStatus.Missing, "backup never uses a same-GUID component with a different identity");
        check(rows.Single(row => row.SourceId == ambiguous).Status == BackupStatus.Ambiguous, "backup identifies ambiguous matches");
        check(rows.Single(row => row.Type == 999).Status == BackupStatus.Unsupported, "backup identifies unsupported types");
        check(stage.Created == null && prod.Created == null && stage.Adds.Count + prod.Adds.Count == 0, "backup analysis is read only");

        check(identityLog.Any(line => line == $"Source CRM endpoint: https://source.example/stage; OrganizationId: {stage.OrganizationId:D}")
            && identityLog.Any(line => line == $"Target CRM endpoint: https://target.example/prod; OrganizationId: {prod.OrganizationId:D}"),
            "cloned IDs are accepted on separate normalized endpoints and both are logged");
        ExpectFailure(() => CreateBuilder(stage, stage, stage.Url, stage.Url).Analyze(release.Id, IgnoreProgress),
            "Source and Target use the same CRM service instance. Select separate connections.", check);

        var sameEndpoint = new BackupCrm { Url = stage.Url, ServiceEndpoint = "https://source.example/Stage/" };
        ExpectFailure(() => CreateBuilder(stage, sameEndpoint, stage.Url, sameEndpoint.Url).Analyze(release.Id, IgnoreProgress),
            "Source and Target resolve to the same CRM environment or a known URL alias. Select separate environments.", check);
        prod.PublishedService = "https://SOURCE.example:443/Stage/XRMServices/2011/Organization.svc/";
        ExpectFailure(() => builder.Build(release.Id, names, rows, IgnoreProgress),
            "Source and Target resolve to the same CRM environment or a known URL alias. Select separate environments.", check);
        check(prod.Created == null && prod.Adds.Count == 0, "a server-published alias blocks writes after analysis");
        prod.PublishedService = null;

        ExpectFailure(() => CreateBuilder(prod, stage, stage.Url, prod.Url).Analyze(release.Id, IgnoreProgress),
            "Could not verify the Source CRM environment. The selected connection URL does not match the live CRM endpoint or a published alias.", check);
        prod.ReportedOrganizationId = Guid.NewGuid();
        ExpectFailure(() => builder.Build(release.Id, names, rows, IgnoreProgress),
            "Could not verify the Target CRM environment. The connected CRM did not return matching organization endpoint information.", check);
        prod.ReportedOrganizationId = null;
        var liveEndpoint = prod.ServiceEndpoint;
        prod.ServiceEndpoint = null;
        ExpectFailure(() => builder.Build(release.Id, names, rows, IgnoreProgress),
            "Could not verify the Target CRM environment. A valid HTTP or HTTPS organization endpoint URL is required.", check);
        prod.ServiceEndpoint = liveEndpoint;
        prod.Records.Remove(targetPublisher);
        ExpectFailure(() => builder.Build(release.Id, names, rows, IgnoreProgress),
            "Publisher 'client' was not found in the target environment.", check);
        check(prod.Created == null && prod.Adds.Count == 0, "missing publisher blocks all writes");
        prod.Records.Add(targetPublisher);
        var existing = prod.Add("solution", "uniquename", names.UniqueName);
        ExpectFailure(() => builder.Build(release.Id, names, rows, IgnoreProgress),
            "Backup solution 'backup_client_v4_52' already exists in the target environment.", check);
        check(prod.Created == null && prod.Adds.Count == 0, "duplicate backup blocks all writes");
        prod.Records.Remove(existing);

        var unsupportedRelease = stage.Add("solution", "friendlyname", "unsupported", "uniquename", "unsupported");
        stage.Component(unsupportedRelease, Guid.NewGuid(), 999);
        var unsupported = builder.Analyze(unsupportedRelease.Id, IgnoreProgress);
        ExpectFailure(() => builder.Build(unsupportedRelease.Id, names, unsupported, IgnoreProgress),
            "There are no matched components to back up.", check);
        check(prod.Created == null, "backup does not create an empty solution");

        var originalId = prod.Records.Single(record => record.Id == firstProd);
        originalId["name"] = "client_/changed.js";
        ExpectFailure(() => builder.Build(release.Id, names, rows, IgnoreProgress),
            "Component analysis changed. Analyze the release again before building.", check);
        check(prod.Created == null, "stale analysis blocks creation");
        originalId["name"] = "client_/first.js";

        prod.FailedComponent = firstProd;
        var id = builder.Build(release.Id, names, rows, IgnoreProgress);
        check(prod.Created.Id == id && prod.Created.GetAttributeValue<string>("uniquename") == names.UniqueName
            && prod.Created.GetAttributeValue<string>("friendlyname") == names.DisplayName
            && prod.Created.GetAttributeValue<string>("version") == names.Version
            && prod.Created.GetAttributeValue<string>("description") == "Backup of client_v4.52 before PROD deployment"
            && prod.Created.GetAttributeValue<EntityReference>("publisherid").Id == targetPublisher.Id
            && !prod.Created.Contains("configurationpageid") && !prod.Created.GetAttributeValue<bool>("ismanaged"),
            "automatic solution fields use the PROD publisher and unmanaged create defaults");
        var zip = builder.Export(id, names.UniqueName);
        check(zip.SequenceEqual(new byte[] { 80, 75, 5, 6 }) && prod.ExportRequest.SolutionName == names.UniqueName
            && !prod.ExportRequest.Managed && stage.ExportRequest == null, "backup exports the exact Target solution as unmanaged");
        prod.ExportRequest = null;
        ExpectFailure(() => builder.Export(id, "another_solution"),
            "The unmanaged backup solution could not be verified in Target.", check);
        check(prod.ExportRequest == null, "name mismatch blocks the export request");

        check(stage.Created == null && stage.Adds.Count == 0, "backup never writes to STAGE");
        check(prod.Adds.Count == 4 && prod.Adds.All(request => !request.AddRequiredComponents && request.SolutionUniqueName == names.UniqueName),
            "backup only attempts matched components with dependencies disabled");
        check(prod.Adds.First().ComponentId == targetEntity.MetadataId && prod.Adds.First().DoNotIncludeSubcomponents,
            "backup retains segmented entity scope");
        check(prod.Adds[1].ComponentType == 2 && prod.Adds[1].ComponentId == targetField.MetadataId,
            "backup adds selected field using its PROD metadata ID after adding its entity");
        check(rows.Single(row => row.SourceId == first).Status == BackupStatus.Failed &&
            rows.Single(row => row.SourceId == first).Details == "CRM add failed" &&
            rows.Single(row => row.SourceId == second).Status == BackupStatus.Added &&
            prod.Adds.Last().ComponentId == secondProd, "backup continues after a component failure and preserves error detail");
    }

    private static void ExpectFailure(Action operation, string message, Action<bool, string> check)
    {
        try
        {
            operation();
            check(false, "Expected validation failure " + message);
        }
        catch (InvalidOperationException error)
        {
            check(error.Message == message, "Backup validation message " + message);
        }
    }

    private sealed class BackupCrm : IOrganizationService
    {
        public Guid OrganizationId = Guid.NewGuid();
        public Guid? ReportedOrganizationId;
        public string Url;
        public string ServiceEndpoint;
        public string PublishedService;
        public readonly List<EntityMetadata> Metadata = new List<EntityMetadata>();
        public readonly List<Entity> Records = new List<Entity>();
        public readonly List<AddSolutionComponentRequest> Adds = new List<AddSolutionComponentRequest>();
        public Entity Created;
        public ExportSolutionRequest ExportRequest;
        public Guid FailedComponent;

        public Entity Add(string table, params string[] fields)
        {
            var row = new Entity(table) { Id = Guid.NewGuid() };
            for (var index = 0; index < fields.Length; index += 2)
                row[fields[index]] = fields[index + 1];
            Records.Add(row);
            return row;
        }

        public void Component(Entity release, Guid objectId, int type, int behavior = 0)
        {
            var row = Add("solutioncomponent");
            row["objectid"] = objectId;
            row["solutionid"] = release.ToEntityReference();
            row["componenttype"] = new OptionSetValue(type);
            row["rootcomponentbehavior"] = new OptionSetValue(behavior);
        }

        public EntityCollection RetrieveMultiple(QueryBase query)
        {
            var expression = (QueryExpression)query;
            var matches = Records.Where(row => row.LogicalName == expression.EntityName);
            bool MatchesCondition(Entity row, ConditionExpression condition)
            {
                var value = row.GetAttributeValue<object>(condition.AttributeName);
                if (value is EntityReference reference) value = reference.Id;
                return condition.Operator == ConditionOperator.Null ? value == null : condition.Values.Contains(value);
            }

            matches = matches.Where(row => expression.Criteria.FilterOperator == LogicalOperator.Or
                ? expression.Criteria.Conditions.Any(condition => MatchesCondition(row, condition))
                : expression.Criteria.Conditions.All(condition => MatchesCondition(row, condition)));
            if (expression.TopCount.HasValue) matches = matches.Take(expression.TopCount.Value);
            return new EntityCollection(matches.ToList());
        }

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            if (request is WhoAmIRequest)
                return new WhoAmIResponse { Results = { ["OrganizationId"] = OrganizationId } };
            if (request is RetrieveCurrentOrganizationRequest)
            {
                var detail = new OrganizationDetail
                {
                    OrganizationId = ReportedOrganizationId ?? OrganizationId,
                    Endpoints = new EndpointCollection { { EndpointType.WebApplication, Url } }
                };
                if (PublishedService != null) detail.Endpoints.Add(EndpointType.OrganizationService, PublishedService);
                return new RetrieveCurrentOrganizationResponse { Results = { ["Detail"] = detail } };
            }
            if (request is RetrieveAllEntitiesRequest)
                return new RetrieveAllEntitiesResponse { Results = { ["EntityMetadata"] = Metadata.ToArray() } };
            if (request is ExportSolutionRequest export)
            {
                ExportRequest = export;
                return new ExportSolutionResponse { Results = { ["ExportSolutionFile"] = new byte[] { 80, 75, 5, 6 } } };
            }
            if (request is AddSolutionComponentRequest add)
            {
                Adds.Add(add);
                if (add.ComponentId == FailedComponent) throw new InvalidOperationException("CRM add failed");
                return new AddSolutionComponentResponse();
            }
            throw new NotSupportedException(request.RequestName);
        }

        public Guid Create(Entity row)
        {
            Created = row;
            row.Id = Guid.NewGuid();
            Records.Add(row);
            return row.Id;
        }

        public Entity Retrieve(string table, Guid id, ColumnSet columns) => Records.Single(row => row.LogicalName == table && row.Id == id);
        public void Update(Entity entity) => throw new NotSupportedException();
        public void Delete(string entityName, Guid id) => throw new NotSupportedException();
        public void Associate(string entityName, Guid id, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        public void Disassociate(string entityName, Guid id, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
    }
}
