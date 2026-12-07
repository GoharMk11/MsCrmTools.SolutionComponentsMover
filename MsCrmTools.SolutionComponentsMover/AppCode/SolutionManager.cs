using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Metadata.Query;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace MsCrmTools.SolutionComponentsMover.AppCode
{
    internal class SolutionManager
    {
        private readonly IOrganizationService service;
        private readonly Action<TimeSpan> retryWait;


        public SolutionManager(IOrganizationService service, Action<TimeSpan> retryWait = null)
        {
            this.service = service;
            this.retryWait = retryWait;
        }

        public IEnumerable<Entity> RetrieveSolutions()
        {
            var qe = new QueryExpression
            {
                EntityName = "solution",
                ColumnSet = new ColumnSet(new[]{
                                            "publisherid", "installedon", "createdon", "version",
                                            "uniquename", "friendlyname", "description",
                                            "ismanaged"
                                        }),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("isvisible", ConditionOperator.Equal, true),
                        new ConditionExpression("uniquename", ConditionOperator.NotEqual, "Default")
                    }
                }
            };

            return RetrieveAll(qe);
        }

        internal Entity CreateRelease(ReleaseName release)
        {
            var duplicate = new QueryExpression("solution") { ColumnSet = new ColumnSet(false), TopCount = 1 };
            duplicate.Criteria.AddCondition("uniquename", ConditionOperator.Equal, release.UniqueName);
            var message = $"Solution '{release.UniqueName}' already exists.";
            if (service.RetrieveMultiple(duplicate).Entities.Count > 0)
                throw new InvalidOperationException(message);

            var publishers = new QueryExpression("publisher")
            {
                ColumnSet = new ColumnSet("friendlyname"),
                TopCount = 2,
                Criteria = new FilterExpression(LogicalOperator.Or)
            };
            publishers.Criteria.AddCondition("uniquename", ConditionOperator.Equal, ReleaseName.Publisher);
            publishers.Criteria.AddCondition("friendlyname", ConditionOperator.Equal, ReleaseName.Publisher);
            var matches = service.RetrieveMultiple(publishers).Entities;
            if (matches.Count != 1)
                throw new InvalidOperationException(matches.Count == 0
                    ? $"Publisher '{ReleaseName.Publisher}' was not found in the connected organization."
                    : $"More than one publisher matches '{ReleaseName.Publisher}' in the connected organization.");

            var publisher = matches[0].ToEntityReference();
            publisher.Name = matches[0].GetAttributeValue<string>("friendlyname") ?? ReleaseName.Publisher;
            var solution = new Entity("solution")
            {
                ["friendlyname"] = release.DisplayName,
                ["uniquename"] = release.UniqueName,
                ["version"] = release.Version,
                ["publisherid"] = publisher
            };
            try
            {
                solution.Id = service.Create(solution);
            }
            catch (System.ServiceModel.FaultException<OrganizationServiceFault> error) when
                (error.Detail?.ErrorCode == unchecked((int)0x80040237) && service.RetrieveMultiple(duplicate).Entities.Count > 0)
            {
                throw new InvalidOperationException(message, error);
            }
            return solution;
        }

        internal List<InputValidationResult> ResolveInputs(IEnumerable<SolutionInput> inputs, string connectedUrl)
        {
            var results = new List<InputValidationResult>();
            var seen = new HashSet<Guid>();
            foreach (var input in inputs)
            {
                var result = new InputValidationResult { Input = input, Error = input.Error };
                results.Add(result);
                if (result.Error != null) continue;
                if (!SolutionInputParser.MatchesEnvironment(input, connectedUrl))
                {
                    result.Error = "URL host, port or organization does not match the active connection.";
                    continue;
                }
                try
                {
                    var query = new QueryExpression("solution")
                    {
                        ColumnSet = new ColumnSet("friendlyname", "uniquename", "ismanaged", "isvisible")
                    };
                    query.Criteria.AddCondition(input.Id.HasValue ? "solutionid" : "uniquename",
                        ConditionOperator.Equal, input.Id.HasValue ? (object)input.Id.Value : input.UniqueName);
                    var matches = service.RetrieveMultiple(query).Entities;
                    if (matches.Count != 1) result.Error = "Solution was not found uniquely in the connected organization.";
                    else if (!matches[0].GetAttributeValue<bool>("isvisible") ||
                        matches[0].GetAttributeValue<string>("uniquename") == "Default")
                        result.Error = "This solution is not available for selection.";
                    else
                    {
                        result.Solution = matches[0];
                        result.Duplicate = !seen.Add(result.Solution.Id);
                    }
                }
                catch (Exception error) { result.Error = error.Message; }
            }
            return results;
        }

        internal BatchPlan Preview(CopySettings settings)
        {
            if (settings.SourceSolutions == null || settings.SourceSolutions.Count == 0)
                throw new InvalidOperationException("Select at least one source solution.");
            if (settings.TargetSolutions == null || settings.TargetSolutions.Count != 1)
                throw new InvalidOperationException("Select exactly one unmanaged target solution.");
            if (!settings.AllComponents && (settings.ComponentsTypes == null || settings.ComponentsTypes.Count == 0))
                throw new InvalidOperationException("Select at least one component type.");

            var target = service.Retrieve("solution", settings.TargetSolutions[0].Id,
                new ColumnSet("friendlyname", "uniquename", "ismanaged", "isvisible"));
            if (target.GetAttributeValue<bool>("ismanaged") || !target.GetAttributeValue<bool>("isvisible") ||
                target.GetAttributeValue<string>("uniquename") == "Default")
                throw new InvalidOperationException("The target must be an existing, visible unmanaged solution.");
            if (settings.SourceSolutions.Any(s => s.Id == target.Id))
                throw new InvalidOperationException("The target cannot also be a source solution.");

            // Resolve all selected IDs again using this organization's service (including manual selections).
            var sources = settings.SourceSolutions.Select(s => service.Retrieve("solution", s.Id,
                new ColumnSet("friendlyname", "uniquename", "ismanaged", "isvisible"))).ToList();
            if (sources.Any(s => !s.GetAttributeValue<bool>("isvisible") || s.GetAttributeValue<string>("uniquename") == "Default"))
                throw new InvalidOperationException("A source solution is no longer available for selection.");
            var components = RetrieveComponentsFromSolutions(sources.Select(s => s.Id).ToList(), settings.ComponentsTypes, settings.AllComponents);

            if (components.Any(c => c.GetAttributeValue<OptionSetValue>("componenttype").Value == 1 &&
                !ComponentCoverage.Behavior(c).HasValue))
                throw new InvalidOperationException("An entity has no inclusion behavior. Review the source solution; copying with an assumed all-assets rule is unsafe.");

            if (settings.CheckBestPractice)
            {
                var entityIds = components.Where(c => c.GetAttributeValue<OptionSetValue>("componenttype").Value == 1 &&
                    ComponentCoverage.Behavior(c) == 0 && !(bool)c.GetAttributeValue<AliasedValue>("solution.ismanaged").Value)
                    .Select(c => c.GetAttributeValue<Guid>("objectid")).Distinct().ToArray();
                if (entityIds.Length > 0)
                {
                    var managed = GetManagedEntities(entityIds);
                    if (managed.Count > 0)
                        throw new InvalidOperationException("Managed entities included with all assets in unmanaged sources: " +
                            string.Join(", ", managed.Take(10).Select(m => m.DisplayName?.UserLocalizedLabel?.Label ?? m.SchemaName)) +
                            (managed.Count > 10 ? " (and more)" : "") +
                            ". Review the sources or deliberately disable the best-practice check.");
                }
            }

            var existing = RetrieveComponentsFromSolutions(new List<Guid> { target.Id }, null, true)
                .GroupBy(ComponentKey).ToDictionary(g => g.Key, g => g.Select(ComponentCoverage.Behavior).ToList());
            var plan = new BatchPlan { Settings = settings, Target = target, RetrievedCount = components.Count };
            plan.Components = components.GroupBy(ComponentKey).Select(group =>
            {
                var first = group.First();
                var type = first.GetAttributeValue<OptionSetValue>("componenttype").Value;
                // The established 380 rule explicitly excludes settings and implicit values.
                var behavior = type == ComponentTypes.EnvironmentVariableDefinition
                    ? 1 : ComponentCoverage.Merge(group.Select(ComponentCoverage.Behavior));
                List<int?> targetBehaviors;
                var present = existing.TryGetValue(group.Key, out targetBehaviors);
                return new PlannedComponent
                {
                    Id = first.GetAttributeValue<Guid>("objectid"), Type = type, Behavior = behavior,
                    Sources = group.Select(c => sources.First(s => s.Id == c.GetAttributeValue<EntityReference>("solutionid").Id)
                        .GetAttributeValue<string>("uniquename")).Distinct().OrderBy(n => n).ToList(),
                    TargetPresent = present,
                    AlreadyExists = present && targetBehaviors.Any(b => ComponentCoverage.Satisfies(b, behavior))
                };
            }).OrderBy(c => c.Type).ThenBy(c => c.Id).ToList();
            if (plan.Components.Any(c => !c.Behavior.HasValue))
                plan.Warnings.Add("Some components have no inclusion behavior; only matching coverage is skipped.");
            plan.Warnings.Add("Required dependencies are not automatically added. A failure does not roll back earlier additions.");
            return plan;
        }

        private static string ComponentKey(Entity component)
        {
            return component.GetAttributeValue<OptionSetValue>("componenttype").Value + ":" + component.GetAttributeValue<Guid>("objectid");
        }

        internal void CopyComponents(BatchPlan preview, Func<bool> cancelled, Action<int, ComponentCopyResult> report, Action<int, string> recovery = null)
        {
            // Re-read and validate immediately before writes. Changed coverage requires a new preview.
            var current = Preview(preview.Settings);
            if (current.Signature != preview.Signature)
                throw new InvalidOperationException("CRM components changed since preview. Run Preview Components again.");
            ContentSnapshots.Validate(preview, service);
            var presentation = preview.Components.ToDictionary(c => c.Key);
            var completed = 0;
            foreach (var component in current.Components)
            {
                if (cancelled()) return; // An in-flight SDK request completes; no rollback is implied.
                PlannedComponent namedComponent;
                presentation.TryGetValue(component.Key, out namedComponent);
                var result = new ComponentCopyResult
                {
                    DisplayName = namedComponent?.DisplayName ?? "Name unavailable",
                    TypeName = namedComponent?.TypeName ?? "Component type " + component.Type,
                    Source = string.Join("; ", component.Sources), Type = component.Type, Id = component.Id,
                    Target = current.Target.GetAttributeValue<string>("uniquename"), Status = "Already Exists", Error = ""
                };
                if (!component.AlreadyExists)
                {
                    RetryOutcome outcome;
                    try
                    {
                        outcome = CopyRetry.Execute(() =>
                        {
                            ContentSnapshots.ValidateOne(namedComponent ?? component, service);
                            var request = new AddSolutionComponentRequest
                            {
                                AddRequiredComponents = false, ComponentId = component.Id, ComponentType = component.Type,
                                SolutionUniqueName = result.Target
                            };
                            if (preview.Settings.OrganizationMajorVersion >= 8)
                                request.DoNotIncludeSubcomponents = component.Behavior == 1 || component.Behavior == 2;
                            if (component.Type == ComponentTypes.EnvironmentVariableDefinition)
                            {
                                request.DoNotIncludeSubcomponents = true;
                                request.IncludedComponentSettingsValues = Array.Empty<string>();
                            }
                            service.Execute(request);
                        }, () => TargetSatisfies(current.Target.Id, component), cancelled, recovery, retryWait);
                    }
                    catch (StaleContentException stale)
                    {
                        if (stale.PreviousWriteAttempts > 0)
                        {
                            result.Status = "Unconfirmed"; result.Attempts = stale.PreviousWriteAttempts;
                            result.Error = stale.Message + " An earlier transient request was not confirmed; review target coverage.";
                            report(++completed, result);
                        }
                        throw;
                    }
                    if (outcome.Status == "Not processed") return;
                    result.Status = outcome.Status; result.Error = outcome.Error;
                    result.Attempts = outcome.Attempts; result.RetryNotes = outcome.Notes;
                }
                report(++completed, result);
            }
        }

        private bool TargetSatisfies(Guid target, PlannedComponent component)
        {
            var query = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("rootcomponentbehavior") };
            query.Criteria.AddCondition("solutionid", ConditionOperator.Equal, target);
            query.Criteria.AddCondition("objectid", ConditionOperator.Equal, component.Id);
            query.Criteria.AddCondition("componenttype", ConditionOperator.Equal, component.Type);
            return RetrieveAll(query).Any(c => ComponentCoverage.Satisfies(ComponentCoverage.Behavior(c), component.Behavior));
        }

        internal List<Entity> RetrieveComponentsFromSolutions(List<Guid> solutionsIds, List<int> componentsTypes, bool allComponents)
        {
            var qe = new QueryExpression("solutioncomponent")
            {
                ColumnSet = new ColumnSet("objectid", "componenttype", "rootcomponentbehavior", "solutionid"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("solutionid", ConditionOperator.In, solutionsIds.ToArray())
                    }
                },
                LinkEntities =
                {
                    new LinkEntity
                    {
                        LinkFromEntityName = "solutioncomponent",
                        LinkFromAttributeName = "solutionid",
                        LinkToAttributeName = "solutionid",
                        LinkToEntityName = "solution",
                        EntityAlias = "solution",
                        Columns = new ColumnSet("ismanaged")
                    }
                }
            };

            if (!allComponents)
            {
                var ce = new ConditionExpression("componenttype", ConditionOperator.In, componentsTypes);

                qe.Criteria.Conditions.Add(ce);
            }

            return RetrieveAll(qe);
        }

        private List<Entity> RetrieveAll(QueryExpression query)
        {
            query.PageInfo = new PagingInfo { PageNumber = 1, Count = 5000 };
            query.AddOrder(query.EntityName == "solution" ? "solutionid" : "solutioncomponentid", OrderType.Ascending);
            var result = new List<Entity>();
            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);
                result.AddRange(page.Entities);
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            } while (page.MoreRecords);
            return result;
        }

        private List<EntityMetadata> GetManagedEntities(params Guid[] ids)
        {
            EntityQueryExpression entityQueryExpressionFull = new EntityQueryExpression
            {
                Properties = new MetadataPropertiesExpression
                {
                    AllProperties = false,
                    PropertyNames =
                    {
                        "DisplayName",
                        "LogicalName",
                        "SchemaName",
                    }
                },
                Criteria = new MetadataFilterExpression
                {
                    Conditions =
                    {
                        new MetadataConditionExpression("MetadataId", MetadataConditionOperator.In, ids),
                        new MetadataConditionExpression("IsManaged", MetadataConditionOperator.Equals, true)
                    }
                }
            };

            RetrieveMetadataChangesRequest request = new RetrieveMetadataChangesRequest
            {
                Query = entityQueryExpressionFull,
                ClientVersionStamp = null
            };

            var fullResponse = (RetrieveMetadataChangesResponse)service.Execute(request);
            return fullResponse.EntityMetadata.ToList();
        }
    }

    internal static class ComponentTypes
    {
        public const int EnvironmentVariableDefinition = 380;
        public const int EnvironmentVariableValue = 381;
        // add others here as needed
    }

    internal sealed class ReleaseName
    {
        internal const string Publisher = "Ameriabank";

        internal static IReadOnlyList<string> Prefixes { get; } =
            Array.AsReadOnly(new[] { "Client", "Loan", "NPA", "DynamicsPlatform" });

        private ReleaseName(string prefix, string number, DateTime date)
        {
            DisplayName = $"{prefix}_v4.{number}";
            UniqueName = DisplayName.Replace('.', '_');
            Version = date.ToString("yyyy.MM.dd", System.Globalization.CultureInfo.InvariantCulture) + ".1";
        }

        internal string DisplayName { get; }
        internal string UniqueName { get; }
        internal string Version { get; }

        internal static ReleaseName Parse(string prefix, string number, DateTime date)
        {
            number = number.Trim();
            return Prefixes.Contains(prefix) && System.Text.RegularExpressions.Regex.IsMatch(number, @"\A[0-9]{1,2}\.[0-9]\z")
                ? new ReleaseName(prefix, number, date)
                : null;
        }


    }

}