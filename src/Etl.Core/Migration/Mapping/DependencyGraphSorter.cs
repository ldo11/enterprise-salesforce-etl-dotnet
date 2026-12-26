namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

/// <summary>
/// Resolves deterministic entity load order using Kahn's topological sort, splits
/// self-referencing lookups (e.g., <c>Parent.Legacy_ID__c</c> on <c>Account</c>) into an explicit
/// 2-pass upsert plan, and rejects multi-entity dependency cycles with an explicit cycle path (R-11).
/// </summary>
public static class DependencyGraphSorter
{
    public static IReadOnlyList<LoadExecutionStep> BuildExecutionPlan(MigrationMappingSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MappingYamlSerializer.NormalizeNullCollections(spec);

        if (spec.Entities.Count == 0)
        {
            return [];
        }

        var entityById = new Dictionary<string, EntityMappingSpec>(StringComparer.OrdinalIgnoreCase);
        var declarationIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var entityIdsByTargetObject = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < spec.Entities.Count; i++)
        {
            EntityMappingSpec entity = spec.Entities[i];
            string id = entity.Id.Trim();
            if (string.IsNullOrEmpty(id))
            {
                throw new InvalidOperationException($"Entity at index {i} has an empty 'id'.");
            }

            if (!entityById.TryAdd(id, entity))
            {
                throw new InvalidOperationException($"Duplicate entity id '{id}' in mapping.yaml.");
            }

            declarationIndex[id] = i;

            if (!string.IsNullOrWhiteSpace(entity.TargetObject))
            {
                string targetObj = entity.TargetObject.Trim();
                if (!entityIdsByTargetObject.TryGetValue(targetObj, out List<string>? list))
                {
                    list = [];
                    entityIdsByTargetObject[targetObj] = list;
                }

                list.Add(id);
            }
        }

        var dependencies = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var selfRefEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            string id = entity.Id.Trim();
            dependencies[id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            dependents[id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            string id = entity.Id.Trim();

            foreach (string rawDep in entity.DependsOn)
            {
                string depId = rawDep.Trim();
                if (string.IsNullOrEmpty(depId))
                {
                    continue;
                }

                if (!entityById.ContainsKey(depId))
                {
                    throw new InvalidOperationException(
                        $"Entity '{id}' dependsOn unknown entity id '{depId}'.");
                }

                if (depId.Equals(id, StringComparison.OrdinalIgnoreCase))
                {
                    selfRefEntities.Add(id);
                    continue;
                }

                dependencies[id].Add(depId);
                dependents[depId].Add(id);
            }

            // Also infer cross-entity and self-referencing dependencies from relationship headers
            foreach (FieldMappingSpec field in entity.Fields)
            {
                if (!SalesforceFieldCatalog.TryParseRelationshipHeader(
                        entity.TargetObject,
                        field.Target,
                        out _,
                        out string parentObject,
                        out _))
                {
                    continue;
                }

                if (parentObject.Equals(entity.TargetObject, StringComparison.OrdinalIgnoreCase))
                {
                    selfRefEntities.Add(id);
                    continue;
                }

                if (entityIdsByTargetObject.TryGetValue(parentObject, out List<string>? parentEntityIds))
                {
                    foreach (string parentId in parentEntityIds)
                    {
                        if (!parentId.Equals(id, StringComparison.OrdinalIgnoreCase))
                        {
                            dependencies[id].Add(parentId);
                            dependents[parentId].Add(id);
                        }
                    }
                }
            }

            if (entity.SelfReferencePass2Fields.Count > 0)
            {
                selfRefEntities.Add(id);
            }
        }

        // Kahn's topological sort with deterministic declaration-index priority
        var inDegree = dependencies.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Count,
            StringComparer.OrdinalIgnoreCase);

        var ready = new List<string>(
            inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));

        var sortedEntityIds = new List<string>(spec.Entities.Count);

        while (ready.Count > 0)
        {
            ready.Sort((a, b) => declarationIndex[a].CompareTo(declarationIndex[b]));
            string current = ready[0];
            ready.RemoveAt(0);
            sortedEntityIds.Add(current);

            foreach (string child in dependents[current])
            {
                inDegree[child]--;
                if (inDegree[child] == 0)
                {
                    ready.Add(child);
                }
            }
        }

        if (sortedEntityIds.Count < spec.Entities.Count)
        {
            string cyclePath = ReconstructCyclePath(spec.Entities, dependencies, inDegree);
            throw new InvalidOperationException(
                $"Circular multi-entity dependency detected in mapping.yaml: {cyclePath}. Break the cycle explicitly before migration.");
        }

        var plan = new List<LoadExecutionStep>(sortedEntityIds.Count + selfRefEntities.Count);

        foreach (string id in sortedEntityIds)
        {
            EntityMappingSpec entity = entityById[id];
            string extIdHeader = entity.EffectiveExternalIdField(spec.Target);
            List<string> allHeaders = entity.Fields.Select(f => f.Target.Trim()).ToList();

            if (!selfRefEntities.Contains(id))
            {
                plan.Add(new LoadExecutionStep(
                    EntityId: id,
                    TargetObject: entity.TargetObject.Trim(),
                    PassNumber: 1,
                    ActiveTargetHeaders: allHeaders,
                    IsSelfReferenceFollowUpPass: false));
                continue;
            }

            List<string> pass2Fields = ResolveSelfReferencePass2Fields(entity);
            if (pass2Fields.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Entity '{id}' ({entity.TargetObject}) has a self-referencing dependency but does not declare 'selfReferencePass2Fields'.");
            }

            var pass2Set = new HashSet<string>(pass2Fields, StringComparer.OrdinalIgnoreCase);
            List<string> pass1Headers = allHeaders.Where(h => !pass2Set.Contains(h)).ToList();

            var pass2Headers = new List<string>(1 + pass2Fields.Count) { extIdHeader };
            foreach (string p2 in pass2Fields)
            {
                if (!p2.Equals(extIdHeader, StringComparison.OrdinalIgnoreCase))
                {
                    pass2Headers.Add(p2);
                }
            }

            plan.Add(new LoadExecutionStep(
                EntityId: id,
                TargetObject: entity.TargetObject.Trim(),
                PassNumber: 1,
                ActiveTargetHeaders: pass1Headers,
                IsSelfReferenceFollowUpPass: false));

            plan.Add(new LoadExecutionStep(
                EntityId: id,
                TargetObject: entity.TargetObject.Trim(),
                PassNumber: 2,
                ActiveTargetHeaders: pass2Headers,
                IsSelfReferenceFollowUpPass: true));
        }

        return plan;
    }

    private static List<string> ResolveSelfReferencePass2Fields(EntityMappingSpec entity)
    {
        if (entity.SelfReferencePass2Fields.Count > 0)
        {
            return entity.SelfReferencePass2Fields.Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
        }

        // Auto-detect ONLY when explicitly not set? Per R-11, require explicit selfReferencePass2Fields declaration!
        return [];
    }

    private static string ReconstructCyclePath(
        IReadOnlyList<EntityMappingSpec> entities,
        IReadOnlyDictionary<string, HashSet<string>> dependencies,
        IReadOnlyDictionary<string, int> remainingInDegree)
    {
        var cycleNodes = new HashSet<string>(
            remainingInDegree.Where(kv => kv.Value > 0).Select(kv => kv.Key),
            StringComparer.OrdinalIgnoreCase);

        string start = entities.First(e => cycleNodes.Contains(e.Id.Trim())).Id.Trim();
        var trail = new List<string> { start };
        var indexByNode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [start] = 0 };

        string current = start;
        while (true)
        {
            string? next = dependencies[current].FirstOrDefault(cycleNodes.Contains);
            if (next is null)
            {
                return string.Join(" -> ", trail);
            }

            if (indexByNode.TryGetValue(next, out int loopStart))
            {
                List<string> loop = trail.GetRange(loopStart, trail.Count - loopStart);
                loop.Add(next);
                loop.Reverse();
                return string.Join(" -> ", loop);
            }

            indexByNode[next] = trail.Count;
            trail.Add(next);
            current = next;
        }
    }
}
