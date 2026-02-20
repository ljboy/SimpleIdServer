using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using SimpleIdServer.Scim;
using SimpleIdServer.Scim.Commands;
using SimpleIdServer.Scim.Commands.Handlers;
using SimpleIdServer.Scim.Domain;
using SimpleIdServer.Scim.Domains;
using SimpleIdServer.Scim.DTOs;
using SimpleIdServer.Scim.Exceptions;
using SimpleIdServer.Scim.Helpers;
using SimpleIdServer.Scim.Infrastructure;
using SimpleIdServer.Scim.Persistence;
using SimpleIdServer.Scim.Resources;

public sealed class ReplaceGroupRepresentationCommandHandler
    : BaseCommandHandler, IReplaceGroupRepresentationCommandHandler
{
    private readonly ISCIMAttributeMappingQueryRepository _scimAttributeMappingQueryRepository;
    private readonly ISCIMSchemaCommandRepository _scimSchemaCommandRepository;
    private readonly ISCIMRepresentationCommandRepository _scimRepresentationCommandRepository;
    private readonly ISCIMRepresentationQueryRepository _scimRepresentationQueryRepository;
    private readonly IRepresentationReferenceSync _representationReferenceSync;
    private readonly IRepresentationHelper _representationHelper;
    private readonly ScimHostOptions _options;

    public ReplaceGroupRepresentationCommandHandler(
        ISCIMAttributeMappingQueryRepository scimAttributeMappingQueryRepository,
        ISCIMSchemaCommandRepository scimSchemaCommandRepository,
        ISCIMRepresentationCommandRepository scimRepresentationCommandRepository,
        ISCIMRepresentationQueryRepository scimRepresentationQueryRepository,
        IRepresentationReferenceSync representationReferenceSync,
        IRepresentationHelper representationHelper,
        IOptions<ScimHostOptions> options,
        IBusHelper busControl) : base(busControl)
    {
        _scimAttributeMappingQueryRepository = scimAttributeMappingQueryRepository;
        _scimSchemaCommandRepository = scimSchemaCommandRepository;
        _scimRepresentationCommandRepository = scimRepresentationCommandRepository;
        _scimRepresentationQueryRepository = scimRepresentationQueryRepository;
        _representationReferenceSync = representationReferenceSync;
        _representationHelper = representationHelper;
        _options = options.Value;
    }

    public async Task<GenericResult<ReplaceRepresentationResult>> Handle(ReplaceRepresentationCommand cmd)
    {
        if (cmd.ResourceType != SCIMResourceTypes.Group)
            throw new InvalidOperationException("ReplaceGroupRepresentationCommandHandler can only handle Groups.");

        var attributeMappings = await _scimAttributeMappingQueryRepository.GetBySourceResourceType(cmd.ResourceType);
        var (existingRepresentation, schema) = await Validate(cmd, attributeMappings);

        // === Parse incoming members robustly ===
        var incomingMembers = ExtractIncomingMembers(cmd.Representation.Attributes.ToDictionary(
            kvp => kvp.Key,
            kvp => (object)kvp.Value));

        // PUT semantics: missing "members" => clear all (ExtractIncomingMembers returns empty list if missing)
        var desiredMemberKeys = new HashSet<string>(
            incomingMembers.Select(m => m.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim()),
            StringComparer.OrdinalIgnoreCase);

        // === Identify schema attrs for members + its children ===
        var membersSchemaAttr = FindMembersSchemaAttribute(schema);
        var membersChildren = schema.Attributes
            .Where(a => string.Equals(a.ParentId, membersSchemaAttr.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var membersValueSchemaAttr = membersChildren.Single(a =>
            string.Equals(a.Name, SCIMConstants.StandardSCIMReferenceProperties.Value, StringComparison.OrdinalIgnoreCase));

        var membersTypeSchemaAttr = membersChildren.SingleOrDefault(a =>
            string.Equals(a.Name, SCIMConstants.StandardSCIMReferenceProperties.Type, StringComparison.OrdinalIgnoreCase));

        var membersRefSchemaAttr = membersChildren.SingleOrDefault(a =>
            string.Equals(a.Name, "$ref", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.Name, "ref", StringComparison.OrdinalIgnoreCase));

        // === Snapshot old state for displayName compare ===
        var oldDisplayName = existingRepresentation.DisplayName;

        // === Apply NON-member attributes only ===
        var attributesWithoutMembers = CloneWithoutMembers(cmd.Representation.Attributes.ToDictionary(
            kvp => kvp.Key,
            kvp => (object)kvp.Value));

        var patchParameters = new List<PatchOperationParameter>
        {
            new PatchOperationParameter
            {
                Operation = SCIMPatchOperations.REPLACE,
                Value = JsonNode.Parse(JsonSerializer.Serialize(attributesWithoutMembers))
            }
        };

        var patchResult = await _representationHelper.Apply(
            existingRepresentation,
            patchParameters,
            attributeMappings,
            true,
            CancellationToken.None);

        var patchOperationsAll = patchResult.Patches.Where(p => p.Attr != null).ToList();

        // Ensure we don't validate/persist "members.*" via normal patch ops
        var patchOperationsNoMembers = patchOperationsAll.Where(p => !IsMembersLeaf(p)).ToList();

        // Mutability + uniqueness checks only for non-members
        var modifiedAttributes = patchOperationsNoMembers
            .Where(p => p.Operation != SCIMPatchOperations.REMOVE &&
                        p.Attr != null &&
                        p.Attr.SchemaAttribute.MultiValued == false)
            .Select(p => p.Attr);

        await _representationHelper.CheckUniqueness(cmd.Realm, modifiedAttributes);
        _representationHelper.CheckMutability(patchOperationsNoMembers);

        // === Compute current members from DB-loaded representation (tracked graph) ===
        var currentEntries = GetCurrentMemberEntries(
            existingRepresentation,
            membersSchemaAttr.Id,
            membersValueSchemaAttr.Id,
            membersRefSchemaAttr?.Id,
            membersTypeSchemaAttr?.Id);

        // Dedup current by key (safety)
        var currentByKey = currentEntries
            .Where(e => !string.IsNullOrWhiteSpace(e.Key))
            .GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var currentKeys = new HashSet<string>(currentByKey.Keys, StringComparer.OrdinalIgnoreCase);

        // === Diff for PUT replace semantics ===
        var keysToRemove = currentKeys.Except(desiredMemberKeys, StringComparer.OrdinalIgnoreCase).ToList();
        var keysToAdd = desiredMemberKeys.Except(currentKeys, StringComparer.OrdinalIgnoreCase).ToList();

        // leaf-upsert lists
        var memberComputedToInsert = new List<SCIMRepresentationAttribute>();
        var memberComputedToUpdate = new List<SCIMRepresentationAttribute>();
        var memberComputedToDelete = new List<SCIMRepresentationAttribute>();

        // Build lookup for incoming by value
        var incomingByValue = incomingMembers
            .Where(m => !string.IsNullOrWhiteSpace(m.Value))
            .GroupBy(m => m.Value.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var keysToKeep = desiredMemberKeys.Intersect(currentKeys, StringComparer.OrdinalIgnoreCase).ToList();

        // === Keep-members leaf sync: $ref ===
        if (membersRefSchemaAttr != null)
        {
            foreach (var key in keysToKeep)
            {
                if (!incomingByValue.TryGetValue(key, out var inc)) continue;
                var cur = currentByKey[key];

                // strict PUT: missing incoming $ref => delete existing $ref leaf
                if (string.IsNullOrWhiteSpace(inc.Ref))
                {
                    if (cur.RefAttr != null) memberComputedToDelete.Add(cur.RefAttr);
                    continue;
                }

                if (cur.RefAttr == null)
                {
                    var refAttr = new SCIMRepresentationAttribute(
                        Guid.NewGuid().ToString(),
                        Guid.NewGuid().ToString(),
                        membersRefSchemaAttr,
                        membersRefSchemaAttr.SchemaId)
                    {
                        SchemaAttribute = membersRefSchemaAttr,
                        SchemaAttributeId = membersRefSchemaAttr.Id,
                        RepresentationId = existingRepresentation.Id,
                        ParentAttributeId = cur.Root.Id,
                        ValueReference = inc.Ref,
                        IsComputed = false
                    };
                    memberComputedToInsert.Add(refAttr);
                }
                else
                {
                    var curRef = cur.RefAttr.ValueReference ?? cur.RefAttr.ValueString;
                    if (!string.Equals(curRef, inc.Ref, StringComparison.Ordinal))
                    {
                        cur.RefAttr.ValueReference = inc.Ref;
                        memberComputedToUpdate.Add(cur.RefAttr);
                    }
                }
            }
        }

        // === Keep-members leaf sync: type ===
        if (membersTypeSchemaAttr != null)
        {
            foreach (var key in keysToKeep)
            {
                if (!incomingByValue.TryGetValue(key, out var inc)) continue;
                var cur = currentByKey[key];

                if (string.IsNullOrWhiteSpace(inc.Type))
                {
                    if (cur.TypeAttr != null) memberComputedToDelete.Add(cur.TypeAttr);
                    continue;
                }

                if (cur.TypeAttr == null)
                {
                    var typeAttr = new SCIMRepresentationAttribute(
                        Guid.NewGuid().ToString(),
                        Guid.NewGuid().ToString(),
                        membersTypeSchemaAttr,
                        membersTypeSchemaAttr.SchemaId)
                    {
                        SchemaAttribute = membersTypeSchemaAttr,
                        SchemaAttributeId = membersTypeSchemaAttr.Id,
                        RepresentationId = existingRepresentation.Id,
                        ParentAttributeId = cur.Root.Id,
                        ValueString = inc.Type,
                        IsComputed = false
                    };
                    memberComputedToInsert.Add(typeAttr);
                }
                else if (!string.Equals(cur.TypeAttr.ValueString, inc.Type, StringComparison.Ordinal))
                {
                    cur.TypeAttr.ValueString = inc.Type;
                    memberComputedToUpdate.Add(cur.TypeAttr);
                }
            }
        }

        // Members to delete (actual Group.members complex values)
        var memberAttrsToDelete = new List<SCIMRepresentationAttribute>();
        foreach (var k in keysToRemove)
        {
            var entry = currentByKey[k];
            memberAttrsToDelete.AddRange(entry.Flat);
        }

        // Members to insert (actual Group.members complex values)
        var memberAttrsToInsert = new List<SCIMRepresentationAttribute>();
        foreach (var k in keysToAdd)
        {
            if (!incomingByValue.TryGetValue(k, out var inc)) continue;

            var root = new SCIMRepresentationAttribute(
                Guid.NewGuid().ToString(),
                Guid.NewGuid().ToString(),
                membersSchemaAttr,
                membersSchemaAttr.SchemaId)
            {
                SchemaAttribute = membersSchemaAttr,
                SchemaAttributeId = membersSchemaAttr.Id,
                RepresentationId = existingRepresentation.Id
            };
            memberAttrsToInsert.Add(root);

            var valueAttr = new SCIMRepresentationAttribute(
                Guid.NewGuid().ToString(),
                Guid.NewGuid().ToString(),
                membersValueSchemaAttr,
                membersValueSchemaAttr.SchemaId)
            {
                SchemaAttribute = membersValueSchemaAttr,
                SchemaAttributeId = membersValueSchemaAttr.Id,
                RepresentationId = existingRepresentation.Id,
                ParentAttributeId = root.Id,
                ValueString = inc.Value
            };
            memberAttrsToInsert.Add(valueAttr);

            if (membersRefSchemaAttr != null && !string.IsNullOrWhiteSpace(inc.Ref))
            {
                var refAttr = new SCIMRepresentationAttribute(
                    Guid.NewGuid().ToString(),
                    Guid.NewGuid().ToString(),
                    membersRefSchemaAttr,
                    membersRefSchemaAttr.SchemaId)
                {
                    SchemaAttribute = membersRefSchemaAttr,
                    SchemaAttributeId = membersRefSchemaAttr.Id,
                    RepresentationId = existingRepresentation.Id,
                    ParentAttributeId = root.Id,
                    ValueReference = inc.Ref,
                    IsComputed = false
                };
                memberAttrsToInsert.Add(refAttr);
            }

            if (membersTypeSchemaAttr != null && !string.IsNullOrWhiteSpace(inc.Type))
            {
                var typeAttr = new SCIMRepresentationAttribute(
                    Guid.NewGuid().ToString(),
                    Guid.NewGuid().ToString(),
                    membersTypeSchemaAttr,
                    membersTypeSchemaAttr.SchemaId)
                {
                    SchemaAttribute = membersTypeSchemaAttr,
                    SchemaAttributeId = membersTypeSchemaAttr.Id,
                    RepresentationId = existingRepresentation.Id,
                    ParentAttributeId = root.Id,
                    ValueString = inc.Type,
                    IsComputed = false
                };
                memberAttrsToInsert.Add(typeAttr);
            }
        }

        var membershipChanged = memberAttrsToDelete.Any() || memberAttrsToInsert.Any();

        // === Build patch ops for ReferenceSync (propagate group<->user references) ===
        var patchOpsForSync = new List<SCIMPatchResult>();

        foreach (var k in keysToRemove)
        {
            var entry = currentByKey[k];

            patchOpsForSync.Add(new SCIMPatchResult
            {
                Operation = SCIMPatchOperations.REMOVE,
                Attr = entry.Root,
                Path = entry.Root.FullPath
            });

            patchOpsForSync.Add(new SCIMPatchResult
            {
                Operation = SCIMPatchOperations.REMOVE,
                Attr = entry.ValueAttr,
                Path = entry.ValueAttr.FullPath
            });
        }

        foreach (var root in memberAttrsToInsert.Where(a =>
                     a.ParentAttributeId == null &&
                     string.Equals(a.SchemaAttributeId, membersSchemaAttr.Id, StringComparison.OrdinalIgnoreCase)))
        {
            var valueChild = memberAttrsToInsert.First(a =>
                string.Equals(a.ParentAttributeId, root.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.SchemaAttributeId, membersValueSchemaAttr.Id, StringComparison.OrdinalIgnoreCase));

            patchOpsForSync.Add(new SCIMPatchResult
            {
                Operation = SCIMPatchOperations.ADD,
                Attr = root,
                Path = root.FullPath
            });

            patchOpsForSync.Add(new SCIMPatchResult
            {
                Operation = SCIMPatchOperations.ADD,
                Attr = valueChild,
                Path = valueChild.FullPath
            });
        }

        var displayNameDifferent = existingRepresentation.DisplayName != oldDisplayName;
        var updateAllReference = displayNameDifferent || membershipChanged;

        var references = await _representationReferenceSync.Sync(
            existingRepresentation.ResourceType,
            existingRepresentation,
            patchOpsForSync,
            cmd.Location,
            schema,
            updateAllReference: updateAllReference,
            isRepresentationRemoved: false);

        // === Persist ===
        await using (var tx = await _scimRepresentationCommandRepository.StartTransaction().ConfigureAwait(false))
        {
            // Non-members
            await _scimRepresentationCommandRepository.BulkDelete(
                patchOperationsNoMembers.Where(p => p.Operation == SCIMPatchOperations.REMOVE).Select(p => p.Attr),
                existingRepresentation.Id);

            await _scimRepresentationCommandRepository.BulkInsert(
                patchOperationsNoMembers.Where(p => p.Operation == SCIMPatchOperations.ADD).Select(p => p.Attr),
                existingRepresentation.Id);

            await _scimRepresentationCommandRepository.BulkUpdate(
                patchOperationsNoMembers.Where(p => p.Operation == SCIMPatchOperations.REPLACE).Select(p => p.Attr));

            // Members (actual Group.members storage)
            if (memberAttrsToDelete.Any())
            {
                await _scimRepresentationCommandRepository.BulkDelete(
                    memberAttrsToDelete,
                    existingRepresentation.Id);
            }

            if (memberAttrsToInsert.Any())
            {
                await _scimRepresentationCommandRepository.BulkInsert(
                    memberAttrsToInsert,
                    existingRepresentation.Id);
            }

            // Keep-members leaf upserts
            if (memberComputedToDelete.Any())
            {
                await _scimRepresentationCommandRepository.BulkDelete(
                    memberComputedToDelete,
                    existingRepresentation.Id);
            }

            if (memberComputedToInsert.Any())
            {
                await _scimRepresentationCommandRepository.BulkInsert(
                    memberComputedToInsert,
                    existingRepresentation.Id);
            }

            if (memberComputedToUpdate.Any())
            {
                await _scimRepresentationCommandRepository.BulkUpdate(
                    memberComputedToUpdate);
            }

            // Reference propagation
            foreach (var reference in references)
            {
                await _scimRepresentationCommandRepository.BulkInsert(reference.AddedRepresentationAttributes, existingRepresentation.Id, true)
                    .ConfigureAwait(false);

                await _scimRepresentationCommandRepository.BulkDelete(reference.RemovedRepresentationAttributes, existingRepresentation.Id, true)
                    .ConfigureAwait(false);

                await _scimRepresentationCommandRepository.BulkUpdate(reference.UpdatedRepresentationAttributes, true)
                    .ConfigureAwait(false);
            }

            await _scimRepresentationCommandRepository.Update(existingRepresentation).ConfigureAwait(false);
            await tx.Commit().ConfigureAwait(false);
        }

        // === IMPORTANT FIX: keep PUT response from being "one step behind" ===
        // We cannot safely re-query here if EF tracking returns the already-tracked instance.
        // Instead, apply all deltas to the in-memory representation and return it.
        var patchLstForInMemory = new List<SCIMPatchResult>();
        patchLstForInMemory.AddRange(patchOperationsNoMembers);

        foreach (var a in memberAttrsToDelete)
            patchLstForInMemory.Add(new SCIMPatchResult { Operation = SCIMPatchOperations.REMOVE, Attr = a, Path = a.FullPath });

        foreach (var a in memberAttrsToInsert)
            patchLstForInMemory.Add(new SCIMPatchResult { Operation = SCIMPatchOperations.ADD, Attr = a, Path = a.FullPath });

        foreach (var a in memberComputedToDelete)
            patchLstForInMemory.Add(new SCIMPatchResult { Operation = SCIMPatchOperations.REMOVE, Attr = a, Path = a.FullPath });

        foreach (var a in memberComputedToInsert)
            patchLstForInMemory.Add(new SCIMPatchResult { Operation = SCIMPatchOperations.ADD, Attr = a, Path = a.FullPath });

        foreach (var a in memberComputedToUpdate)
            patchLstForInMemory.Add(new SCIMPatchResult { Operation = SCIMPatchOperations.REPLACE, Attr = a, Path = a.FullPath });

        existingRepresentation.Apply(references?.ToList() ?? new List<RepresentationSyncResult>(), patchLstForInMemory);
        existingRepresentation.RefreshHierarchicalAttributesCache();

        return GenericResult<ReplaceRepresentationResult>.Ok(
            ReplaceRepresentationResult.Ok(existingRepresentation, patchOperationsNoMembers)
        );
    }

    private async Task<(SCIMRepresentation, SCIMSchema)> Validate(
        ReplaceRepresentationCommand cmd,
        IEnumerable<SCIMAttributeMapping> attributeMappings)
    {
        var requestedSchemas = cmd.Representation.Schemas;
        if (!requestedSchemas.Any())
            throw new SCIMBadSyntaxException(string.Format(Global.AttributeMissing, StandardSCIMRepresentationAttributes.Schemas));

        var schema = await _scimSchemaCommandRepository.FindRootSCIMSchemaByResourceType(cmd.ResourceType);
        if (schema == null) throw new SCIMSchemaNotFoundException();

        var allSchemas = new List<string> { schema.Id };
        allSchemas.AddRange(schema.SchemaExtensions.Select(s => s.Schema));
        var unsupportedSchemas = requestedSchemas.Where(s => !allSchemas.Contains(s));
        if (unsupportedSchemas.Any())
            throw new SCIMBadSyntaxException(string.Format(Global.SchemasAreUnknown, string.Join(",", unsupportedSchemas)));

        var existingRepresentation = await _scimRepresentationQueryRepository.FindSCIMRepresentationById(
            cmd.Realm,
            cmd.Id,
            cmd.ResourceType,
            new GetSCIMResourceParameter(),
            CancellationToken.None);

        if (existingRepresentation == null)
            throw new SCIMNotFoundException(string.Format(Global.ResourceNotFound, cmd.Id));

        var schemas = await _scimSchemaCommandRepository.FindSCIMSchemaByIdentifiers(requestedSchemas);
        _representationHelper.ExtractSCIMRepresentationFromJSON(
            cmd.Representation.Attributes,
            cmd.Representation.ExternalId,
            schema,
            schemas.Where(s => s.Id != schema.Id).ToList(),
            attributeMappings);

        return (existingRepresentation, schema);
    }

    private sealed record IncomingMember(string Value, string? Ref, string? Type);

    private static Dictionary<string, object> CloneWithoutMembers(IDictionary<string, object> attrs)
    {
        var clone = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in attrs)
        {
            if (string.Equals(kvp.Key, "members", StringComparison.OrdinalIgnoreCase)) continue;
            clone[kvp.Key] = kvp.Value;
        }
        return clone;
    }

    private static List<IncomingMember> ExtractIncomingMembers(IDictionary<string, object> attributes)
    {
        var membersKey = attributes.Keys.FirstOrDefault(k => string.Equals(k, "members", StringComparison.OrdinalIgnoreCase));
        if (membersKey == null) return new List<IncomingMember>();

        var raw = attributes[membersKey];
        if (raw == null) return new List<IncomingMember>();

        var result = new List<IncomingMember>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value, string? r, string? t)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            value = value.Trim();
            if (!seen.Add(value)) return;
            result.Add(new IncomingMember(value, r, t));
        }

        if (raw is JsonElement je)
        {
            ParseJsonElementMembers(je, Add);
            return result;
        }

        if (raw is JsonArray ja)
        {
            foreach (var node in ja) ParseJsonNodeMember(node, Add);
            return result;
        }

        if (raw is JsonNode jn && jn is JsonArray ja2)
        {
            foreach (var node in ja2) ParseJsonNodeMember(node, Add);
            return result;
        }

        if (raw is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
                ParseUnknownMemberItem(item, Add);
            return result;
        }

        if (raw is string s)
        {
            Add(s, null, null);
            return result;
        }

        return result;
    }

    private static void ParseJsonElementMembers(JsonElement je, Action<string?, string?, string?> add)
    {
        if (je.ValueKind != JsonValueKind.Array) return;

        foreach (var item in je.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                string? v = null, r = null, t = null;
                if (item.TryGetProperty("value", out var pv) && pv.ValueKind == JsonValueKind.String) v = pv.GetString();
                if (item.TryGetProperty("$ref", out var pr) && pr.ValueKind == JsonValueKind.String) r = pr.GetString();
                if (item.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String) t = pt.GetString();
                add(v, r, t);
            }
            else if (item.ValueKind == JsonValueKind.String)
            {
                add(item.GetString(), null, null);
            }
        }
    }

    private static void ParseJsonNodeMember(JsonNode? node, Action<string?, string?, string?> add)
    {
        if (node == null) return;

        if (node is JsonValue jv)
        {
            add(jv.ToString(), null, null);
            return;
        }

        if (node is JsonObject jo)
        {
            string? v = jo["value"]?.GetValue<string>();
            string? r = jo["$ref"]?.GetValue<string>();
            string? t = jo["type"]?.GetValue<string>();
            add(v, r, t);
        }
    }

    private static void ParseUnknownMemberItem(object? item, Action<string?, string?, string?> add)
    {
        if (item == null) return;

        if (item is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Object)
            {
                string? v = null, r = null, t = null;
                if (je.TryGetProperty("value", out var pv) && pv.ValueKind == JsonValueKind.String) v = pv.GetString();
                if (je.TryGetProperty("$ref", out var pr) && pr.ValueKind == JsonValueKind.String) r = pr.GetString();
                if (je.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String) t = pt.GetString();
                add(v, r, t);
            }
            else if (je.ValueKind == JsonValueKind.String)
            {
                add(je.GetString(), null, null);
            }
            return;
        }

        if (item is JsonNode jn)
        {
            ParseJsonNodeMember(jn, add);
            return;
        }

        if (item is string s)
        {
            add(s, null, null);
            return;
        }

        if (item is IDictionary<string, object> dict)
        {
            dict.TryGetValue("value", out var vObj);
            dict.TryGetValue("$ref", out var rObj);
            dict.TryGetValue("type", out var tObj);
            add(vObj?.ToString(), rObj?.ToString(), tObj?.ToString());
            return;
        }
    }

    private sealed record MemberEntry(
        string Key,
        SCIMRepresentationAttribute Root,
        SCIMRepresentationAttribute ValueAttr,
        SCIMRepresentationAttribute? RefAttr,
        SCIMRepresentationAttribute? TypeAttr,
        List<SCIMRepresentationAttribute> Flat);

    private static List<MemberEntry> GetCurrentMemberEntries(
        SCIMRepresentation rep,
        string membersSchemaAttrId,
        string membersValueSchemaAttrId,
        string? membersRefSchemaAttrId,
        string? membersTypeSchemaAttrId)
    {
        var roots = rep.FlatAttributes
            .Where(a => a.ParentAttributeId == null &&
                        string.Equals(a.SchemaAttributeId, membersSchemaAttrId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var entries = new List<MemberEntry>();

        foreach (var root in roots)
        {
            var flat = rep.FlatAttributes
                .Where(a => string.Equals(a.Id, root.Id, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(a.ParentAttributeId, root.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var valueAttr = flat
                .Where(a => string.Equals(a.ParentAttributeId, root.Id, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(a.SchemaAttributeId, membersValueSchemaAttrId, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.ValueString))
                ?? flat.FirstOrDefault(a =>
                    string.Equals(a.ParentAttributeId, root.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.SchemaAttributeId, membersValueSchemaAttrId, StringComparison.OrdinalIgnoreCase));

            if (valueAttr == null) continue;

            SCIMRepresentationAttribute? refAttr = null;
            if (!string.IsNullOrWhiteSpace(membersRefSchemaAttrId))
            {
                var refs = flat.Where(a =>
                    string.Equals(a.ParentAttributeId, root.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.SchemaAttributeId, membersRefSchemaAttrId, StringComparison.OrdinalIgnoreCase)).ToList();

                refAttr = refs.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.ValueReference) || !string.IsNullOrWhiteSpace(a.ValueString))
                          ?? refs.FirstOrDefault();
            }

            SCIMRepresentationAttribute? typeAttr = null;
            if (!string.IsNullOrWhiteSpace(membersTypeSchemaAttrId))
            {
                var types = flat.Where(a =>
                    string.Equals(a.ParentAttributeId, root.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.SchemaAttributeId, membersTypeSchemaAttrId, StringComparison.OrdinalIgnoreCase)).ToList();

                typeAttr = types.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.ValueString)) ?? types.FirstOrDefault();
            }

            var key = valueAttr.ValueString?.Trim() ?? string.Empty;
            entries.Add(new MemberEntry(key, root, valueAttr, refAttr, typeAttr, flat));
        }

        return entries;
    }

    private static SCIMSchemaAttribute FindMembersSchemaAttribute(SCIMSchema schema)
    {
        var members = schema.Attributes.FirstOrDefault(a =>
            a.MultiValued &&
            string.Equals(a.Name, "members", StringComparison.OrdinalIgnoreCase));

        if (members == null)
            throw new InvalidOperationException("Cannot find Group.members schema attribute.");

        return members;
    }

    private static bool IsMembersLeaf(SCIMPatchResult p)
    {
        var fp = p.Attr?.FullPath;
        return !string.IsNullOrWhiteSpace(fp) &&
               fp.StartsWith("members", StringComparison.OrdinalIgnoreCase);
    }
}
