using System.Net;
using System.Text.Json.Nodes;
using Movewise.Core.Deploy;
using Movewise.Core.Export;

namespace Movewise.App.Demo;

/// <summary>
/// An in-memory Microsoft Graph for the demo tenants. It understands the requests Movewise makes: collections,
/// items by ID (including Intune's <c>('id')</c> form), assignments, simple <c>$filter</c>s (eq, startswith, and, or),
/// <c>$top</c>, SharePoint sites by address, and an app's assignments, owners, signing certificates and claims, and
/// gallery templates. Writes change the in-memory tenant, so deploy and rollback can be tried.
/// </summary>
sealed class DemoGraph : IGraphWriter
{
    const string Hidden = "__";
    readonly Dictionary<string, List<JsonObject>> _collections = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, JsonObject> _objects = new(StringComparer.OrdinalIgnoreCase);
    readonly object _gate = new();

    public DemoGraph Add(string collection, params JsonObject[] items)
    {
        if (!_collections.TryGetValue(collection, out var list))
            _collections[collection] = list = [];
        list.AddRange(items);
        return this;
    }

    /// <summary>Makes each collection exist, empty unless it has items, so reading a type the demo has none of finds nothing.</summary>
    public DemoGraph EnsureCollections(IEnumerable<string> collections)
    {
        foreach (var collection in collections)
            _collections.TryAdd(collection, []);
        return this;
    }

    public DemoGraph Object(string path, JsonObject value)
    {
        _objects[path] = value;
        return this;
    }

    /// <summary>
    /// Entra ID and SharePoint settings every tenant has. Contoso and Fabrikam differ in a few, so the demo shows
    /// settings being changed, a sign-in method switched off, and settings that already match being skipped.
    /// </summary>
    public DemoGraph Settings(bool contoso)
    {
        const string methods = "v1.0/policies/authenticationMethodsPolicy/authenticationMethodConfigurations/";
        static JsonObject Method(string type, string id, bool enabled) => JsonNode.Parse($$"""
            { "@odata.type": "#microsoft.graph.{{type}}AuthenticationMethodConfiguration", "id": "{{id}}", "state": "{{(enabled ? "enabled" : "disabled")}}",
              "includeTargets": [ { "targetType": "group", "id": "all_users" } ] }
            """)!.AsObject();

        return Object("v1.0/policies/authorizationPolicy", JsonNode.Parse($$"""
                { "id": "authorizationPolicy", "displayName": "Authorization Policy", "allowInvitesFrom": "{{(contoso ? "adminsAndGuestInviters" : "everyone")}}",
                  "blockMsolPowerShell": true, "defaultUserRolePermissions": { "allowedToCreateApps": {{(contoso ? "false" : "true")}},
                  "allowedToCreateSecurityGroups": false, "allowedToCreateTenants": false, "allowedToReadOtherUsers": true } }
                """)!.AsObject())
            .Object("v1.0/policies/authenticationMethodsPolicy", JsonNode.Parse("""
                { "id": "authenticationMethodsPolicy", "displayName": "Authentication Methods Policy", "policyVersion": "1.5",
                  "registrationEnforcement": { "authenticationMethodsRegistrationCampaign": { "state": "enabled", "snoozeDurationInDays": 1,
                  "includeTargets": [ { "id": "all_users", "targetType": "group", "targetedAuthenticationMethod": "microsoftAuthenticator" } ], "excludeTargets": [] } } }
                """)!.AsObject())
            .Object(methods + "MicrosoftAuthenticator", Method("microsoftAuthenticator", "MicrosoftAuthenticator", true))
            .Object(methods + "Fido2", Method("fido2", "Fido2", contoso))
            .Object(methods + "Sms", Method("sms", "Sms", !contoso))
            .Object(methods + "Voice", Method("voice", "Voice", false))
            .Object(methods + "Email", Method("email", "Email", true))
            .Object(methods + "SoftwareOath", Method("softwareOath", "SoftwareOath", false))
            .Object(methods + "TemporaryAccessPass", Method("temporaryAccessPass", "TemporaryAccessPass", contoso))
            .Object("v1.0/policies/crossTenantAccessPolicy/default", JsonNode.Parse($$"""
                { "isServiceDefault": false, "inboundTrust": { "isMfaAccepted": {{(contoso ? "true" : "false")}}, "isCompliantDeviceAccepted": false, "isHybridAzureADJoinedDeviceAccepted": false },
                  "b2bCollaborationInbound": { "usersAndGroups": { "accessType": "allowed", "targets": [ { "target": "AllUsers", "targetType": "user" } ] } } }
                """)!.AsObject())
            .Object("v1.0/admin/sharepoint/settings", JsonNode.Parse($$"""
                { "sharingCapability": "{{(contoso ? "existingExternalUserSharingOnly" : "externalUserAndGuestSharing")}}",
                  "sharingDomainRestrictionMode": "{{(contoso ? "allowList" : "none")}}",
                  "sharingAllowedDomainList": {{(contoso ? "[\"northwind.example\"]" : "[]")}}, "sharingBlockedDomainList": [],
                  "isResharingByExternalUsersEnabled": false, "deletedUserPersonalSiteRetentionPeriodInDays": 30,
                  "allowedDomainGuidsForSyncApp": ["{{(contoso ? "11111111-1111-1111-1111-111111111111" : "22222222-2222-2222-2222-222222222222")}}"] }
                """)!.AsObject());
    }

    public async Task<JsonObject> GetObjectAsync(string path, CancellationToken ct = default)
    {
        await Pause(ct);
        lock (_gate)
        {
            var (basePath, query) = Split(path);
            if (_objects.TryGetValue(basePath, out var found))
                return Visible(found);

            // SharePoint: v1.0/sites/{host}:{path}, or a search.
            if (basePath.StartsWith("v1.0/sites/", StringComparison.OrdinalIgnoreCase))
            {
                var address = "https://" + basePath["v1.0/sites/".Length..].Replace(":", "");
                return Visible(Items("v1.0/sites").FirstOrDefault(s => string.Equals(Text(s, "webUrl"), address, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound(path));
            }
            if (basePath.Equals("v1.0/sites", StringComparison.OrdinalIgnoreCase) && query.TryGetValue("search", out var search))
                return Page(Items("v1.0/sites").Where(s => Text(s, "displayName").Contains(search, StringComparison.OrdinalIgnoreCase) || Text(s, "webUrl").Contains(search, StringComparison.OrdinalIgnoreCase)), query);

            if (_collections.ContainsKey(basePath))
                return Page(Filter(Items(basePath), query), query);

            var (item, sub) = Find(basePath) ?? throw NotFound(path);
            // An app's custom claims are one object, and missing until set; other parts are lists.
            return sub is null ? Visible(item)
                : item[Hidden + sub] is JsonObject part ? (JsonObject)part.DeepClone()
                : sub.Equals("claimsPolicy", StringComparison.OrdinalIgnoreCase) ? throw NotFound(path)
                : new JsonObject { ["value"] = (item[Hidden + sub] ?? new JsonArray()).DeepClone() };
        }
    }

    public async Task<IReadOnlyList<JsonObject>> GetCollectionAsync(string path, CancellationToken ct = default)
    {
        var page = await GetObjectAsync(path, ct);
        return page["value"]?.AsArray().OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList() ?? [];
    }

    public async Task<JsonObject?> PostAsync(string path, JsonNode body, CancellationToken ct = default)
    {
        await Pause(ct);
        lock (_gate)
        {
            var (basePath, _) = Split(path);
            if (basePath.StartsWith("v1.0/applicationTemplates/", StringComparison.OrdinalIgnoreCase) && basePath.EndsWith("/instantiate", StringComparison.OrdinalIgnoreCase))
                return Instantiate(basePath.Split('/')[2], Text(body.AsObject(), "displayName")) ?? throw NotFound(path);
            if (_collections.TryGetValue(basePath, out var list))
            {
                var created = (JsonObject)body.DeepClone();
                // Graph gives most items an ID; a cross-tenant partner is known by its tenant ID instead.
                if (IdOf(basePath) == "id")
                    created["id"] = Guid.NewGuid().ToString();
                created["createdDateTime"] = DateTimeOffset.UtcNow.ToString("o");
                // What the service sets itself: a new authentication strength is always a custom one, and an app's
                // service principal takes its name from the app.
                if (basePath.EndsWith("authenticationStrengthPolicies", StringComparison.OrdinalIgnoreCase))
                    created["policyType"] = "custom";
                if (basePath.Equals("v1.0/servicePrincipals", StringComparison.OrdinalIgnoreCase) && created["displayName"] is null)
                {
                    var registration = Items("v1.0/applications").FirstOrDefault(a => Text(a, "appId") == Text(created, "appId"));
                    created["displayName"] = registration is not null ? Text(registration, "displayName") : _appNames.GetValueOrDefault(Text(created, "appId"), Text(created, "appId"));
                    created["servicePrincipalType"] = "Application";
                }
                // A new registration gets a new app ID.
                if (basePath.Equals("v1.0/applications", StringComparison.OrdinalIgnoreCase))
                    created["appId"] = Guid.NewGuid().ToString();
                list.Add(created);
                return Visible(created);
            }

            var (item, sub) = Find(basePath) ?? throw NotFound(path);
            switch (sub?.ToLowerInvariant())
            {
                case "assign":
                    // Most take "assignments"; scripts and enrollment settings name the list after themselves.
                    item[Hidden + "assignments"] = body.AsObject().Select(p => p.Value).OfType<JsonArray>().FirstOrDefault()?.DeepClone() ?? new JsonArray();
                    return null;
                case "targetapps":
                    item["apps"] = body["apps"]?.DeepClone();
                    return null;
                case "approleassignedto":
                    // A user or group given access to an app.
                    var assignment = (JsonObject)body.DeepClone();
                    assignment["id"] = Guid.NewGuid().ToString();
                    assignment["principalType"] = _collections.TryGetValue("v1.0/groups", out var groups) && groups.Any(g => Text(g, "id") == Text(assignment, "principalId")) ? "Group" : "User";
                    HiddenList(item, "appRoleAssignedTo").Add(assignment);
                    return (JsonObject)assignment.DeepClone();
                case "addtokensigningcertificate":
                    // A new SAML signing certificate: only its public details come back.
                    var thumbprint = Convert.ToHexString(Guid.NewGuid().ToByteArray()) + "0000AB12";
                    if (item["keyCredentials"] is not JsonArray keys)
                        item["keyCredentials"] = keys = [];
                    keys.Add(new JsonObject { ["keyId"] = Guid.NewGuid().ToString(), ["usage"] = "Sign", ["customKeyIdentifier"] = thumbprint });
                    return new JsonObject { ["thumbprint"] = thumbprint, ["endDateTime"] = body["endDateTime"]?.DeepClone() };
                case "claimsmappingpolicies/$ref":
                    var policyId = LastSegment(body["@odata.id"]);
                    var policy = Items("v1.0/policies/claimsMappingPolicies").FirstOrDefault(p => Text(p, "id") == policyId);
                    HiddenList(item, "claimsMappingPolicies").Add(policy is null ? new JsonObject { ["id"] = policyId } : Visible(policy));
                    return null;
                case "owners/$ref":
                    HiddenList(item, "owners").Add(new JsonObject { ["@odata.type"] = "#microsoft.graph.user", ["id"] = LastSegment(body["@odata.id"]) });
                    return null;
                case "assignments" or "localizednotificationmessages":
                    // Autopilot and terms: one assignment at a time. Notification templates: one message at a time.
                    if (item[Hidden + sub] is not JsonArray added)
                        item[Hidden + sub] = added = [];
                    added.Add(body.DeepClone());
                    return (JsonObject)body.DeepClone();
                case "updatedefinitionvalues":
                    // Administrative templates: the settings, all at once. Kept the way Graph returns them when read,
                    // with the definition and presentations expanded, rather than as the bindings that were sent.
                    item[Hidden + "definitionValues"] = new JsonArray((body["added"] as JsonArray ?? []).OfType<JsonObject>()
                        .Select(added => (JsonNode)new JsonObject
                        {
                            ["id"] = Guid.NewGuid().ToString(),
                            ["enabled"] = added["enabled"]?.DeepClone(),
                            ["definition"] = new JsonObject { ["id"] = LastKey(added["definition@odata.bind"]) },
                            ["presentationValues"] = new JsonArray((added["presentationValues"] as JsonArray ?? []).OfType<JsonObject>()
                                .Select(value =>
                                {
                                    var read = (JsonObject)value.DeepClone();
                                    read.Remove("presentation@odata.bind");
                                    read["id"] = Guid.NewGuid().ToString();
                                    read["presentation"] = new JsonObject { ["id"] = LastKey(value["presentation@odata.bind"]) };
                                    return (JsonNode)read;
                                }).ToArray()),
                        }).ToArray());
                    return null;
                default:
                    throw new GraphException(HttpStatusCode.BadRequest, "BadRequest", $"The demo tenant can't handle POST {path}.");
            }
        }
    }

    /// <summary>Changes a settings object, or an item of a collection, in place.</summary>
    public async Task PatchAsync(string path, JsonNode body, CancellationToken ct = default)
    {
        await Pause(ct);
        lock (_gate)
        {
            var (basePath, _) = Split(path);
            var target = _objects.TryGetValue(basePath, out var found) ? found
                : Find(basePath) is ({ } item, var sub) ? sub is null ? item : Part(item, sub)
                : throw NotFound(path);
            foreach (var (name, value) in body.AsObject())
                target[name] = value?.DeepClone();
        }
    }

    /// <summary>Replaces an item of a collection with the given one; its ID and hidden parts (assignments) stay.</summary>
    public async Task PutAsync(string path, JsonNode body, CancellationToken ct = default)
    {
        await Pause(ct);
        lock (_gate)
        {
            var (basePath, _) = Split(path);
            var (item, _) = Find(basePath) ?? throw NotFound(path);
            foreach (var name in item.Select(p => p.Key).Where(k => k != "id" && !k.StartsWith(Hidden, StringComparison.Ordinal)).ToList())
                item.Remove(name);
            foreach (var (name, value) in body.AsObject().Where(p => p.Key != "id"))
                item[name] = value?.DeepClone();
        }
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        await Pause(ct);
        lock (_gate)
        {
            var (basePath, _) = Split(path);
            foreach (var (collection, list) in _collections)
            {
                var gone = list.Where(i => Matches(basePath, collection, Text(i, IdOf(collection)))).ToList();
                if (gone.Count == 0)
                    continue;
                list.RemoveAll(gone.Contains);
                // Deleting a registration deletes its service principal too.
                if (collection.Equals("v1.0/applications", StringComparison.OrdinalIgnoreCase) && _collections.TryGetValue("v1.0/servicePrincipals", out var principals))
                    principals.RemoveAll(p => gone.Any(a => Text(a, "appId") == Text(p, "appId")));
                return;
            }

            // An app's assignment (appRoleAssignedTo/{id}) or owner (owners/{id}/$ref).
            if (Find(basePath) is ({ } item, { } sub) && sub.Split('/') is [var name, var id, ..]
                && item[Hidden + name] is JsonArray entries && entries.OfType<JsonObject>().FirstOrDefault(e => Text(e, "id") == Uri.UnescapeDataString(id)) is { } entry)
            {
                entries.Remove(entry);
                return;
            }
            throw NotFound(path);
        }
    }

    (JsonObject Item, string? Sub)? Find(string basePath)
    {
        foreach (var (collection, list) in _collections.OrderByDescending(c => c.Key.Length))
        {
            if (!basePath.StartsWith(collection, StringComparison.OrdinalIgnoreCase) || basePath.Length == collection.Length)
                continue;
            var rest = basePath[collection.Length..];
            string id, remainder;
            if (rest.StartsWith("('", StringComparison.Ordinal) && rest.IndexOf("')", StringComparison.Ordinal) is var close and > 0)
            {
                id = rest[2..close];
                remainder = rest[(close + 2)..];
            }
            else if (rest.StartsWith('/'))
            {
                var parts = rest[1..].Split('/', 2);
                id = parts[0];
                remainder = parts.Length > 1 ? "/" + parts[1] : "";
            }
            else
            {
                continue;
            }

            id = Uri.UnescapeDataString(id);
            var item = list.FirstOrDefault(i => string.Equals(Text(i, IdOf(collection)), id, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
                return (item, remainder.Length > 1 ? remainder[1..] : null);
        }
        // An app's custom claims are only in beta; the app is the same one.
        if (basePath.StartsWith("beta/servicePrincipals/", StringComparison.OrdinalIgnoreCase))
            return Find("v1.0/" + basePath["beta/".Length..]);
        return null;
    }

    /// <summary>A part of an item kept as one object, such as an app's custom claims, made when first changed.</summary>
    static JsonObject Part(JsonObject item, string name)
    {
        if (item[Hidden + name] is not JsonObject part)
            item[Hidden + name] = part = [];
        return part;
    }

    /// <summary>
    /// Makes an app from a gallery template: its registration, with the template's app roles, and its service principal.
    /// Null when there's no such template.
    /// </summary>
    JsonObject? Instantiate(string templateId, string displayName)
    {
        var template = Items("v1.0/applicationTemplates").FirstOrDefault(t => Text(t, "id") == Uri.UnescapeDataString(templateId));
        if (template is null)
            return null;
        var appId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToString("o");
        var application = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(), ["appId"] = appId, ["displayName"] = displayName, ["createdDateTime"] = now,
            ["appRoles"] = template[Hidden + "appRoles"]?.DeepClone() ?? new JsonArray(),
        };
        var principal = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(), ["appId"] = appId, ["displayName"] = displayName, ["createdDateTime"] = now,
            ["servicePrincipalType"] = "Application", ["applicationTemplateId"] = Text(template, "id"), ["tags"] = new JsonArray("WindowsAzureActiveDirectoryIntegratedApp"),
        };
        Add("v1.0/applications", application);
        Add("v1.0/servicePrincipals", principal);
        return new JsonObject { ["application"] = Visible(application), ["servicePrincipal"] = Visible(principal) };
    }

    static string IdOf(string collection) =>
        collection.Equals("v1.0/policies/crossTenantAccessPolicy/partners", StringComparison.OrdinalIgnoreCase) ? "tenantId" : "id";

    static bool Matches(string basePath, string collection, string id) =>
        basePath.Equals($"{collection}/{id}", StringComparison.OrdinalIgnoreCase)
        || basePath.Equals($"{collection}/{Uri.EscapeDataString(id)}", StringComparison.OrdinalIgnoreCase)
        || basePath.Equals($"{collection}('{id}')", StringComparison.OrdinalIgnoreCase);

    IEnumerable<JsonObject> Items(string collection) => _collections.TryGetValue(collection, out var list) ? list : [];

    readonly Dictionary<string, string> _appNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names of other organizations' apps, by app ID: what a service principal created for one is called.</summary>
    public DemoGraph KnowsApps(IEnumerable<(string AppId, string Name)> apps)
    {
        foreach (var (appId, name) in apps)
            _appNames[appId] = name;
        return this;
    }

    static JsonArray HiddenList(JsonObject item, string name)
    {
        if (item[Hidden + name] is not JsonArray list)
            item[Hidden + name] = list = [];
        return list;
    }

    // The last segment of a reference such as "https://graph.microsoft.com/v1.0/directoryObjects/{id}".
    static string LastSegment(JsonNode? reference) => reference?.ToString().TrimEnd('/').Split('/')[^1] ?? "";

    static JsonObject Page(IEnumerable<JsonObject> items, Dictionary<string, string> query)
    {
        if (query.TryGetValue("$top", out var top) && int.TryParse(top, out var count))
            items = items.Take(count);
        return new JsonObject { ["value"] = new JsonArray(items.Select(i => (JsonNode?)Visible(i)).ToArray()) };
    }

    /// <summary>Handles the filters Movewise sends: "a eq 'x'", "startswith(a,'x')", "tags/any(t:t eq 'x')", joined by and/or.</summary>
    static IEnumerable<JsonObject> Filter(IEnumerable<JsonObject> items, Dictionary<string, string> query)
    {
        if (!query.TryGetValue("$filter", out var filter))
            return items;
        var any = filter.Split(" or ", StringSplitOptions.TrimEntries)
            .Select(part => part.Split(" and ", StringSplitOptions.TrimEntries))
            .ToList();
        return items.Where(item => any.Any(all => all.All(condition => Test(item, condition))));
    }

    static bool Test(JsonObject item, string condition)
    {
        if (condition.StartsWith("startswith(", StringComparison.OrdinalIgnoreCase))
        {
            var inner = condition["startswith(".Length..].TrimEnd(')');
            var comma = inner.IndexOf(',');
            return Text(item, inner[..comma].Trim()).StartsWith(Literal(inner[(comma + 1)..]), StringComparison.OrdinalIgnoreCase);
        }
        if (condition.StartsWith("tags/any(", StringComparison.OrdinalIgnoreCase))
        {
            var value = Literal(condition[(condition.IndexOf(" eq ", StringComparison.Ordinal) + 4)..].TrimEnd(')'));
            return (item["tags"] as JsonArray ?? []).Any(t => string.Equals(t?.ToString(), value, StringComparison.OrdinalIgnoreCase));
        }
        var eq = condition.IndexOf(" eq ", StringComparison.Ordinal);
        if (eq < 0)
            return true;
        return string.Equals(Text(item, condition[..eq].Trim()), Literal(condition[(eq + 4)..]), StringComparison.OrdinalIgnoreCase);
    }

    static string Literal(string text)
    {
        text = text.Trim();
        return text.Length >= 2 && text[0] == '\'' && text[^1] == '\'' ? text[1..^1].Replace("''", "'") : text;
    }

    static (string BasePath, Dictionary<string, string> Query) Split(string path)
    {
        var question = path.IndexOf('?');
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (question < 0)
            return (path, query);
        foreach (var pair in path[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals > 0)
                query[pair[..equals]] = Uri.UnescapeDataString(pair[(equals + 1)..]);
        }
        return (path[..question], query);
    }

    /// <summary>A copy without the demo's own bookkeeping (stored assignments).</summary>
    static JsonObject Visible(JsonObject item)
    {
        var copy = (JsonObject)item.DeepClone();
        foreach (var key in copy.Select(p => p.Key).Where(k => k.StartsWith(Hidden, StringComparison.Ordinal)).ToList())
            copy.Remove(key);
        return copy;
    }

    // The last ('id') in a binding such as "./groupPolicyDefinitions('d1')/presentations('p1')".
    static string? LastKey(JsonNode? binding) =>
        binding?.ToString() is { } text && text.LastIndexOf("('", StringComparison.Ordinal) is var start and >= 0
            ? text[(start + 2)..].TrimEnd(')', '\'')
            : null;

    static string Text(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    static GraphException NotFound(string path) => new(HttpStatusCode.NotFound, "Request_ResourceNotFound", $"Nothing at {path} in the demo tenant.");

    // A little delay, so progress messages show as they would against a real tenant.
    static Task Pause(CancellationToken ct) => Task.Delay(25, ct);
}
