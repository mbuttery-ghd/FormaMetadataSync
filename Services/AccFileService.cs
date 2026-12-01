using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.DataManagement;
using Autodesk.DataManagement.Model;
using Autodesk.SDKManager;

namespace AccC3DMetadata.Services
{
    /// <summary>
    /// Provides all ACC / BIM 360 API operations used by the sync pipeline:
    /// hub and project discovery via the Data Management SDK, item-path resolution,
    /// custom attribute definition lookup, attribute value read, and attribute value write.
    /// </summary>
    /// <remarks>
    /// Two distinct API surfaces are used:
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>Autodesk.DataManagement SDK</b> — hub, project, folder, and item navigation.
    ///   </description></item>
    ///   <item><description>
    ///     <b>BIM 360 Document Management REST API (<c>bim360/docs/v1</c>)</b> — custom attribute
    ///     definitions, reading attribute values via <c>versions:batch-get</c>, and writing via
    ///     <c>custom-attributes:batch-update</c>.
    ///   </description></item>
    /// </list>
    /// All project IDs passed to the Document Management API must have the <c>"b."</c> prefix
    /// stripped — see <see cref="StripBPrefix"/>.
    /// </remarks>
    internal class AccFileService
    {
        // ── API base URLs ──────────────────────────────────────────────────────────

        /// <summary>BIM 360 / ACC Document Management API base URL.</summary>
        private const string Bim360DocsBase = "https://developer.api.autodesk.com/bim360/docs/v1";

        /// <summary>Autodesk Data Management API base URL — used for item-parent lookup.</summary>
        private const string DataManagementBase = "https://developer.api.autodesk.com/data/v1";

        /// <summary>OSS v2 base URL — used for the signed S3 direct-to-cloud upload flow.</summary>
        private const string OssBase = "https://developer.api.autodesk.com/oss/v2";

        // ── Fields ─────────────────────────────────────────────────────────────────

        /// <summary>Lazily created SDK client; recreated whenever the token changes.</summary>
        private DataManagementClient _dm;

        /// <summary>Token string that was used to create <see cref="_dm"/>.</summary>
        private string _dmToken;

        /// <summary>
        /// Shared <see cref="HttpClient"/> for all raw REST calls.
        /// A single instance is reused across calls to avoid socket exhaustion.
        /// </summary>
        private readonly HttpClient _http = new();

        /// <summary>
        /// Session-scoped cache mapping a local DWG file path to its resolved ACC identifiers.
        /// Avoids repeating the expensive folder-tree walk within a single AutoCAD session.
        /// Static so the cache survives across multiple <see cref="AccFileService"/> instances
        /// created within the same AutoCAD session.
        /// </summary>
        private static readonly Dictionary<
            string,
            (string hub, string project, string item)
        > _itemCache = new();

        // ── SDK client helper ──────────────────────────────────────────────────────

        /// <summary>
        /// Returns a <see cref="DataManagementClient"/> authenticated with the supplied token,
        /// reusing the existing instance when the token has not changed.
        /// </summary>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        private DataManagementClient Dm(string accessToken)
        {
            // Recreate the client only when the token changes — the SDK client is not thread-safe
            // across token boundaries, but within a single sync operation the token is constant.
            if (_dm == null || accessToken != _dmToken)
            {
                _dmToken = accessToken;
                _dm = new DataManagementClient(
                    authenticationProvider: new StaticAuthenticationProvider(accessToken)
                );
            }
            return _dm;
        }

        // ── Item discovery ─────────────────────────────────────────────────────────

        /// <summary>
        /// Resolves the ACC hub ID and project ID from the local path of a DWG that was opened
        /// via the Autodesk Desktop Connector, without performing a full item search.
        /// Use this overload when the item ID is already known from the config file.
        /// </summary>
        /// <param name="localPath">
        /// Absolute path to the locally-synced DWG file, e.g.
        /// <c>C:\Users\…\Autodesk Docs\MyHub\MyProject\Drawings\Sheet.dwg</c>.
        /// </param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>A tuple of <c>(hubId, projectId)</c> in their raw SDK form.</returns>
        /// <exception cref="InvalidOperationException">
        /// The path does not match the Desktop Connector folder structure, or the hub/project
        /// cannot be found in the authenticated account.
        /// </exception>
        public async Task<(string hubId, string projectId)> ResolveHubAndProjectAsync(
            string localPath,
            string accessToken
        )
        {
            var (hubName, projectName, _, _) = ParseDesktopConnectorPath(localPath);
            if (hubName == null)
                throw new InvalidOperationException(
                    $"Drawing path does not appear to be inside an Autodesk Desktop Connector folder.\nPath: {localPath}"
                );

            return await LookupHubAndProjectAsync(hubName, projectName, accessToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Derives the ACC hub ID, project ID, and item ID from a DWG opened via the
        /// Autodesk Desktop Connector by navigating the ACC folder tree.
        /// </summary>
        /// <param name="localPath">
        /// Absolute path to the locally-synced DWG file. The Desktop Connector embeds the hub
        /// and project names as path segments:
        /// <c>%USERPROFILE%\Autodesk Docs\{hub}\{project}\{…}\{file}.dwg</c>.
        /// </param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>A tuple of <c>(hubId, projectId, itemId)</c>.</returns>
        /// <exception cref="InvalidOperationException">
        /// The path does not match the Desktop Connector structure, the hub or project is not
        /// found, or the file cannot be located in any top-level folder of the project.
        /// </exception>
        public async Task<(
            string hubId,
            string projectId,
            string itemId
        )> ResolveItemFromDrawingPathAsync(string localPath, string accessToken)
        {
            // Return early if we have already resolved this path in the current session.
            if (_itemCache.TryGetValue(localPath, out var cached))
                return cached;

            var (hubName, projectName, folderPath, fileName) = ParseDesktopConnectorPath(localPath);
            if (hubName == null)
                throw new InvalidOperationException(
                    $"Drawing path does not appear to be inside an Autodesk Desktop Connector folder.\n"
                        + $"Path: {localPath}\n"
                        + "Add an explicit <DrawingItem itemId=\"...\"> to your .accsync.xml config to override."
                );

            var (hubId, projectId) = await LookupHubAndProjectAsync(
                    hubName,
                    projectName,
                    accessToken
                )
                .ConfigureAwait(false);

            var topFolders = await Dm(accessToken)
                .GetProjectTopFoldersAsync(hubId, projectId)
                .ConfigureAwait(false);
            var topFolderList = topFolders?.Data?.ToList() ?? new List<TopFolderData>();

            string itemId = null;

            // Primary strategy: navigate folder-by-folder using the path extracted from the DC local path.
            // This is significantly faster than a full recursive search when the ACC folder structure
            // mirrors the Desktop Connector sync path.
            if (folderPath.Length > 0)
            {
                foreach (TopFolderData folder in topFolderList)
                {
                    itemId = await TryNavigateAndFindAsync(
                            projectId,
                            folder.Id,
                            folderPath,
                            0,
                            fileName,
                            accessToken
                        )
                        .ConfigureAwait(false);
                    if (itemId != null)
                        break;
                }
            }

            // Fallback: collect every name match across the entire project, then pick the
            // candidate whose folder path most closely matches the path derived from the DC
            // local path. This prevents the wrong file being selected when multiple files
            // share the same name in different folders.
            if (itemId == null)
            {
                var allMatches = new List<(string itemId, string[] path)>();
                foreach (TopFolderData folder in topFolderList)
                {
                    var found = await SearchFolderForAllMatchesAsync(
                            projectId,
                            folder.Id,
                            fileName,
                            accessToken,
                            Array.Empty<string>()
                        )
                        .ConfigureAwait(false);
                    allMatches.AddRange(found);
                }

                if (allMatches.Count > 0)
                {
                    itemId = allMatches
                        .OrderByDescending(m => CountMatchingTrailingSegments(m.path, folderPath))
                        .First()
                        .itemId;
                }
            }

            if (itemId == null)
            {
                throw new InvalidOperationException(
                    $"Could not find '{fileName}' in ACC project '{projectName}'. "
                        + "Add an explicit <DrawingItem itemId=\"...\"> to your .accsync.xml config."
                );
            }

            var result = (hubId, projectId, itemId);
            _itemCache[localPath] = result; // Cache so repeated sync commands within a session are fast.
            return result;
        }

        /// <summary>
        /// Shared hub-and-project resolution used by both public discovery methods.
        /// Looks up the hub and project by display name using the Data Management SDK and
        /// returns their raw IDs (including any <c>b.</c> prefix).
        /// </summary>
        /// <param name="hubName">Display name of the ACC hub (typically the Autodesk account/team name).</param>
        /// <param name="projectName">Display name of the ACC project within that hub.</param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>A tuple of <c>(hubId, projectId)</c>.</returns>
        /// <exception cref="InvalidOperationException">
        /// The hub or project cannot be found; the exception message lists the available names
        /// to assist with diagnosis.
        /// </exception>
        private async Task<(string hubId, string projectId)> LookupHubAndProjectAsync(
            string hubName,
            string projectName,
            string accessToken
        )
        {
            var hubs = await Dm(accessToken).GetHubsAsync().ConfigureAwait(false);
            var hub = FindByName(hubs?.Data, h => h.Attributes?.Name, hubName);
            if (hub == null)
            {
                var available = string.Join(
                    ", ",
                    hubs?.Data?.Select(h => h.Attributes?.Name) ?? Enumerable.Empty<string>()
                );
                throw new InvalidOperationException(
                    $"ACC hub '{hubName}' not found. Available hubs: [{available}]"
                );
            }

            var projects = await Dm(accessToken).GetHubProjectsAsync(hub.Id).ConfigureAwait(false);
            var project = FindByName(projects?.Data, p => p.Attributes?.Name, projectName);
            if (project == null)
            {
                var available = string.Join(
                    ", ",
                    projects?.Data?.Select(p => p.Attributes?.Name) ?? Enumerable.Empty<string>()
                );
                throw new InvalidOperationException(
                    $"ACC project '{projectName}' not found in hub '{hub.Attributes?.Name}'. Available projects: [{available}]"
                );
            }

            return (hub.Id, project.Id);
        }

        /// <summary>
        /// Walks the ACC folder tree step-by-step using the display-name segments in
        /// <paramref name="folderPath"/>, then searches the terminal folder for
        /// <paramref name="fileName"/>. Returns the item ID on success, or <c>null</c> if
        /// any segment of the path is not found.
        /// </summary>
        /// <param name="projectId">ACC project ID (may include the <c>b.</c> prefix).</param>
        /// <param name="folderId">ID of the folder to examine at this recursion level.</param>
        /// <param name="folderPath">Ordered array of intermediate folder display names.</param>
        /// <param name="depth">Current index into <paramref name="folderPath"/>.</param>
        /// <param name="fileName">Display name of the target file.</param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>The item ID string, or <c>null</c> if the file is not found.</returns>
        private async Task<string> TryNavigateAndFindAsync(
            string projectId,
            string folderId,
            string[] folderPath,
            int depth,
            string fileName,
            string accessToken
        )
        {
            var contents = await Dm(accessToken)
                .GetFolderContentsAsync(projectId, folderId)
                .ConfigureAwait(false);
            if (contents?.Data == null)
                return null;

            if (depth >= folderPath.Length)
            {
                // We have reached the target folder — look for the file by display name.
                foreach (dynamic entry in contents.Data)
                {
                    try
                    {
                        // FolderContents.Data is a polymorphic collection of items and sub-folders;
                        // we use dynamic and check Type to skip sub-folders at this level.
                        string type = entry.Type?.ToString();
                        if (string.Equals(type, "folders", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string displayName = (string)entry.Attributes?.DisplayName;
                        if (
                            string.Equals(displayName, fileName, StringComparison.OrdinalIgnoreCase)
                        )
                            return (string)entry.Id;
                    }
                    catch
                    { /* Malformed entry from the SDK — skip and continue. */
                    }
                }
                return null;
            }

            // We are still descending — find the sub-folder whose name matches folderPath[depth].
            string targetName = folderPath[depth];
            foreach (dynamic entry in contents.Data)
            {
                try
                {
                    string type = entry.Type?.ToString();
                    if (!string.Equals(type, "folders", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string displayName = (string)entry.Attributes?.DisplayName;
                    if (string.Equals(displayName, targetName, StringComparison.OrdinalIgnoreCase))
                        return await TryNavigateAndFindAsync(
                                projectId,
                                (string)entry.Id,
                                folderPath,
                                depth + 1,
                                fileName,
                                accessToken
                            )
                            .ConfigureAwait(false);
                }
                catch
                { /* Malformed entry — skip. */
                }
            }
            return null;
        }

        /// <summary>
        /// Recursively searches all folders under <paramref name="folderId"/> for files whose
        /// display name matches <paramref name="fileName"/> (case-insensitive), collecting every
        /// match together with the folder path from the search root down to the containing folder.
        /// The caller scores the returned matches against the expected DC path and picks the best.
        /// </summary>
        /// <param name="projectId">ACC project ID.</param>
        /// <param name="folderId">Root folder ID for this search pass.</param>
        /// <param name="fileName">Display name of the target file.</param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <param name="currentPath">Folder names accumulated from the search root to this folder.</param>
        /// <returns>All matching <c>(itemId, folderPath)</c> pairs found anywhere in the subtree.</returns>
        private async Task<List<(string itemId, string[] path)>> SearchFolderForAllMatchesAsync(
            string projectId,
            string folderId,
            string fileName,
            string accessToken,
            string[] currentPath
        )
        {
            var matches = new List<(string, string[])>();
            var contents = await Dm(accessToken)
                .GetFolderContentsAsync(projectId, folderId)
                .ConfigureAwait(false);
            if (contents?.Data == null)
                return matches;

            var subfolders = new List<(string id, string name)>();

            foreach (dynamic entry in contents.Data)
            {
                try
                {
                    string type = entry.Type?.ToString();
                    string displayName = (string)entry.Attributes?.DisplayName;

                    if (string.Equals(type, "folders", StringComparison.OrdinalIgnoreCase))
                        subfolders.Add(((string)entry.Id, displayName));
                    else if (
                        string.Equals(displayName, fileName, StringComparison.OrdinalIgnoreCase)
                    )
                        matches.Add(((string)entry.Id, currentPath));
                }
                catch
                { /* Malformed entry — skip. */
                }
            }

            foreach (var (subId, subName) in subfolders)
            {
                var subMatches = await SearchFolderForAllMatchesAsync(
                        projectId,
                        subId,
                        fileName,
                        accessToken,
                        [.. currentPath, subName]
                    )
                    .ConfigureAwait(false);
                matches.AddRange(subMatches);
            }

            return matches;
        }

        /// <summary>
        /// Counts how many trailing segments of <paramref name="candidatePath"/> match the
        /// trailing segments of <paramref name="expectedPath"/> (case-insensitive).
        /// Used to score fallback search results against the folder path derived from the DC
        /// local path so the closest match is selected when duplicate filenames exist.
        /// </summary>
        private static int CountMatchingTrailingSegments(
            string[] candidatePath,
            string[] expectedPath
        )
        {
            int count = 0;
            int ci = candidatePath.Length - 1;
            int ei = expectedPath.Length - 1;
            while (
                ci >= 0
                && ei >= 0
                && string.Equals(
                    candidatePath[ci],
                    expectedPath[ei],
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                count++;
                ci--;
                ei--;
            }
            return count;
        }

        // ── ACC custom attribute definitions ───────────────────────────────────────

        /// <summary>
        /// Fetches all custom attribute definitions for the folder that contains the target DWG
        /// and returns two bidirectional lookup maps.
        /// </summary>
        /// <remarks>
        /// The Document Management API scopes definitions to a folder, not to a project, so the
        /// parent folder ID of the DWG item must be supplied. The folder ID is obtained via
        /// <see cref="GetItemParentFolderIdAsync"/>.
        /// <para>
        /// The API may return definition IDs as either JSON numbers or JSON strings depending on
        /// the account configuration. <see cref="JsonScalarToString"/> normalises both to C# strings.
        /// </para>
        /// </remarks>
        /// <param name="projectId">
        /// ACC project ID — the <c>b.</c> prefix is stripped internally before use in the URL.
        /// </param>
        /// <param name="folderId">
        /// URN of the folder that contains the DWG item. Must be URL-encoded in the request;
        /// this method handles encoding internally.
        /// </param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>
        /// A tuple of two dictionaries (both case-insensitive):
        /// <list type="bullet">
        ///   <item><description><c>nameToId</c> — maps attribute display name → definition ID.</description></item>
        ///   <item><description><c>idToName</c> — maps definition ID → attribute display name.</description></item>
        /// </list>
        /// </returns>
        public async Task<(
            Dictionary<string, string> nameToId,
            Dictionary<string, string> idToName
        )> GetAttributeDefinitionMapsAsync(string projectId, string folderId, string accessToken)
        {
            string dmProjectId = StripBPrefix(projectId); // Document Management API does not use the "b." prefix.

            var nameToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var idToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // The endpoint defaults to 10 results per page, so page through at the 200 maximum
            // until a short page is returned.
            const int pageSize = 200;
            for (int offset = 0; ; offset += pageSize)
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{Bim360DocsBase}/projects/{dmProjectId}/folders/{Uri.EscapeDataString(folderId)}"
                        + $"/custom-attribute-definitions?limit={pageSize}&offset={offset}"
                );
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    accessToken
                );

                var response = await _http.SendAsync(request).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                using var doc = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                );
                var root = doc.RootElement;

                // The response may be a bare array or wrapped under "data" or "results" depending on
                // the API version and account tier — probe all three shapes defensively.
                var defsArray =
                    root.ValueKind == JsonValueKind.Array ? root
                    : root.TryGetProperty("results", out var r) ? r
                    : root.TryGetProperty("data", out var d) ? d
                    : default;

                if (defsArray.ValueKind != JsonValueKind.Array)
                    break; // No definitions found; return whatever has been collected so far.

                int count = 0;
                foreach (var def in defsArray.EnumerateArray())
                {
                    count++;
                    string id = def.TryGetProperty("id", out var idProp)
                        ? JsonScalarToString(idProp)
                        : null;
                    string name = def.TryGetProperty("name", out var nameProp)
                        ? nameProp.GetString()
                        : null;
                    if (id != null && name != null)
                    {
                        nameToId[name] = id;
                        idToName[id] = name;
                    }
                }

                if (count < pageSize)
                    break;
            }

            return (nameToId, idToName);
        }

        /// <summary>
        /// Ensures every name in <paramref name="attributeNames"/> exists as a custom attribute
        /// definition on <paramref name="folderId"/>, creating any that are missing as
        /// <c>string</c> (text field) definitions.
        /// </summary>
        /// <param name="projectId">ACC project ID (the <c>b.</c> prefix is stripped internally).</param>
        /// <param name="folderId">URN of the folder that scopes the definitions.</param>
        /// <param name="attributeNames">The attribute names the config requires.</param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <param name="progress">Optional sink for per-attribute status messages.</param>
        /// <returns>The names of the definitions that were created.</returns>
        public async Task<List<string>> EnsureAttributeDefinitionsAsync(
            string projectId,
            string folderId,
            IEnumerable<string> attributeNames,
            string accessToken,
            IProgress<string> progress = null
        )
        {
            progress?.Report("Checking Autodesk Forma custom attributes…");
            var (nameToId, _) = await GetAttributeDefinitionMapsAsync(
                    projectId,
                    folderId,
                    accessToken
                )
                .ConfigureAwait(false);

            var missing = attributeNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(n => !nameToId.ContainsKey(n))
                .ToList();

            var created = new List<string>();
            for (int i = 0; i < missing.Count; i++)
            {
                progress?.Report($"Creating attribute {i + 1} of {missing.Count}: {missing[i]}…");
                await CreateAttributeDefinitionAsync(projectId, folderId, missing[i], accessToken)
                    .ConfigureAwait(false);
                created.Add(missing[i]);
            }

            return created;
        }

        /// <summary>
        /// Creates a single <c>string</c>-typed custom attribute definition on a folder.
        /// </summary>
        private async Task CreateAttributeDefinitionAsync(
            string projectId,
            string folderId,
            string name,
            string accessToken
        )
        {
            string dmProjectId = StripBPrefix(projectId);
            var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{Bim360DocsBase}/projects/{dmProjectId}/folders/{Uri.EscapeDataString(folderId)}/custom-attribute-definitions"
            )
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { name, type = "string" }),
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Could not create custom attribute '{name}' ({(int)response.StatusCode}): {detail}"
                );
            }
        }

        /// <summary>
        /// Fetches the current custom attribute values for a single ACC item using the
        /// <c>versions:batch-get</c> endpoint and returns them keyed by attribute name.
        /// Also captures the resolved version URN required for subsequent write operations.
        /// </summary>
        /// <remarks>
        /// The batch-get endpoint accepts item lineage URNs and returns the tip version's data,
        /// including its version-specific URN which is different from the lineage URN and is
        /// required by the <c>custom-attributes:batch-update</c> write endpoint.
        /// <para>
        /// Attribute names are resolved from the response's inline <c>name</c> field where
        /// available; when absent, the numeric <c>id</c> field is resolved against
        /// <paramref name="idToName"/>.
        /// </para>
        /// </remarks>
        /// <param name="projectId">
        /// ACC project ID — the <c>b.</c> prefix is stripped internally.
        /// </param>
        /// <param name="itemId">
        /// The item lineage URN (e.g. <c>urn:adsk.wipprod:dm.lineage:…</c>), as returned by
        /// the folder contents endpoint.
        /// </param>
        /// <param name="idToName">
        /// Definition-ID-to-name map from <see cref="GetAttributeDefinitionMapsAsync"/>, used
        /// as a fallback when the response omits the inline name.
        /// </param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>
        /// A tuple of:
        /// <list type="bullet">
        ///   <item><description>
        ///     <c>values</c> — case-insensitive dictionary of attribute name → current value
        ///     (value is <c>null</c> for attributes that exist but have no value set).
        ///   </description></item>
        ///   <item><description>
        ///     <c>versionUrn</c> — the tip version URN needed by
        ///     <see cref="PatchCustomAttributesAsync"/>, or <c>null</c> if the response did not
        ///     include it.
        ///   </description></item>
        /// </list>
        /// </returns>
        public async Task<(
            Dictionary<string, string> values,
            string versionUrn
        )> GetCustomAttributesAsync(
            string projectId,
            string itemId,
            Dictionary<string, string> idToName,
            String accessToken
        )
        {
            string dmProjectId = StripBPrefix(projectId);

            // The batch-get endpoint accepts an array of URNs so multiple items can be fetched
            // in one round-trip; we always send exactly one because the orchestrator works item-by-item.
            string body = JsonSerializer.Serialize(new { urns = new[] { itemId } });
            var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{Bim360DocsBase}/projects/{dmProjectId}/versions:batch-get"
            )
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            var root = doc.RootElement;

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string versionUrn = null;

            // Response shape: { "results": [ { "urn": "…", "customAttributes": [ { "id": 123, "name": "…", "value": "…" } ] } ] }
            if (
                !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array
            )
                return (values, versionUrn);

            // We sent one URN so there is at most one result — process the first element only.
            foreach (var version in results.EnumerateArray())
            {
                // Capture the version-specific URN — this differs from the item lineage URN we sent
                // and is required as the path parameter for the batch-update write call.
                if (version.TryGetProperty("urn", out var urnProp))
                    versionUrn = urnProp.GetString();
                else if (version.TryGetProperty("id", out var idProp))
                    versionUrn = idProp.GetString(); // Some API versions use "id" instead of "urn".

                if (!version.TryGetProperty("customAttributes", out var customAttrs))
                    break;

                foreach (var attr in customAttrs.EnumerateArray())
                {
                    // Prefer the inline "name" field; fall back to resolving the numeric "id" via the map.
                    string name = attr.TryGetProperty("name", out var nameProp)
                        ? nameProp.GetString()
                        : null;
                    if (name == null)
                    {
                        string defId = attr.TryGetProperty("id", out var defIdProp)
                            ? JsonScalarToString(defIdProp)
                            : null;
                        if (defId != null)
                            idToName.TryGetValue(defId, out name);
                    }

                    // A JSON null value means the attribute exists but has no value assigned.
                    string val =
                        attr.TryGetProperty("value", out var valProp)
                        && valProp.ValueKind != JsonValueKind.Null
                            ? valProp.GetString()
                            : null;

                    if (name != null)
                        values[name] = val;
                }
                break; // Only one result expected.
            }

            return (values, versionUrn);
        }

        /// <summary>
        /// Returns the parent folder ID of a given ACC item by inspecting the item's
        /// <c>relationships.parent</c> link in the Data Management API response.
        /// This folder ID is required by <see cref="GetAttributeDefinitionMapsAsync"/> because
        /// the Document Management API scopes attribute definitions to folders, not projects.
        /// </summary>
        /// <param name="projectId">ACC project ID (may include the <c>b.</c> prefix).</param>
        /// <param name="itemId">Item lineage URN — URL-encoded before use in the request path.</param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        /// <returns>
        /// The folder ID string, or <c>null</c> if the parent relationship is absent from
        /// the response (which should not occur for a valid item).
        /// </returns>
        public async Task<string> GetItemParentFolderIdAsync(
            string projectId,
            string itemId,
            string accessToken
        )
        {
            var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{DataManagementBase}/projects/{projectId}/items/{Uri.EscapeDataString(itemId)}"
            );
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            var root = doc.RootElement;

            // Navigate: data → relationships → parent → data → id
            if (!root.TryGetProperty("data", out var data))
                return null;
            if (!data.TryGetProperty("relationships", out var rels))
                return null;
            if (!rels.TryGetProperty("parent", out var parent))
                return null;
            if (!parent.TryGetProperty("data", out var parentData))
                return null;
            return parentData.TryGetProperty("id", out var id) ? id.GetString() : null;
        }

        /// <summary>
        /// Writes updated custom attribute values to an ACC item version via a single
        /// <c>custom-attributes:batch-update</c> POST call.
        /// </summary>
        /// <remarks>
        /// The API endpoint is:
        /// <c>POST /bim360/docs/v1/projects/{projectId}/versions/{versionUrn}/custom-attributes:batch-update</c>
        /// <para>
        /// The request body is a flat JSON array: <c>[ { "id": defId, "value": "…" }, … ]</c>.
        /// Attribute definition IDs returned by the definitions endpoint are numeric integers;
        /// the API expects them as JSON numbers, not strings, so IDs that parse as <c>long</c>
        /// are serialised as numbers rather than as quoted strings.
        /// </para>
        /// </remarks>
        /// <param name="projectId">
        /// ACC project ID — the <c>b.</c> prefix is stripped internally before use in the URL.
        /// </param>
        /// <param name="versionUrn">
        /// The version-specific URN captured from the <see cref="GetCustomAttributesAsync"/>
        /// response (distinct from the item lineage URN).
        /// </param>
        /// <param name="updates">
        /// Collection of <c>(definitionId, value)</c> pairs to write. The definition IDs come
        /// from the <c>nameToId</c> map built by <see cref="GetAttributeDefinitionMapsAsync"/>.
        /// </param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        public async Task PatchCustomAttributesAsync(
            string projectId,
            string versionUrn,
            IEnumerable<(string definitionId, string value)> updates,
            string accessToken
        )
        {
            string cleanProjectId = StripBPrefix(projectId);

            // Build the flat array body. Definition IDs from the API are often integers serialised
            // as strings in our nameToId map; the batch-update endpoint requires them as JSON numbers,
            // so we parse back to long where possible.
            var entries = new List<object>();
            foreach (var (defId, value) in updates)
            {
                if (long.TryParse(defId, out long numId))
                    entries.Add(new { id = numId, value }); // Numeric ID — serialise as JSON number.
                else
                    entries.Add(new { id = defId, value }); // String/GUID ID — serialise as JSON string.
            }

            string json = JsonSerializer.Serialize(entries);
            var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{Bim360DocsBase}/projects/{cleanProjectId}/versions/{Uri.EscapeDataString(versionUrn)}/custom-attributes:batch-update"
            )
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }

        // ── File upload (config editor writes accsync.xml to ACC) ──────────────────

        /// <summary>
        /// Uploads <paramref name="content"/> to ACC as a file named <paramref name="fileName"/>
        /// inside <paramref name="folderId"/>, creating a new item if one does not already exist
        /// with that name, or a new version of the existing item otherwise.
        /// </summary>
        /// <remarks>
        /// Follows the standard Data Management API upload sequence: create a storage object,
        /// upload the bytes to it via the OSS v2 signed-S3 flow, then create or version the item.
        /// </remarks>
        /// <param name="projectId">ACC project ID, including the <c>"b."</c> prefix.</param>
        /// <param name="folderId">URN of the destination folder.</param>
        /// <param name="fileName">Display name to give the uploaded file.</param>
        /// <param name="content">The file's raw bytes.</param>
        /// <param name="accessToken">A valid 3-legged Bearer access token.</param>
        public async Task UploadFileToFolderAsync(
            string projectId,
            string folderId,
            string fileName,
            byte[] content,
            string accessToken
        )
        {
            string storageUrn = await CreateStorageObjectAsync(
                    projectId,
                    folderId,
                    fileName,
                    accessToken
                )
                .ConfigureAwait(false);
            var (bucketKey, objectKey) = ParseStorageUrn(storageUrn);
            await UploadBytesToOssAsync(bucketKey, objectKey, content, accessToken)
                .ConfigureAwait(false);

            string existingItemId = await FindItemIdInFolderAsync(
                    projectId,
                    folderId,
                    fileName,
                    accessToken
                )
                .ConfigureAwait(false);

            if (existingItemId == null)
                await CreateItemAsync(projectId, folderId, fileName, storageUrn, accessToken)
                    .ConfigureAwait(false);
            else
                await CreateVersionAsync(
                        projectId,
                        existingItemId,
                        fileName,
                        storageUrn,
                        accessToken
                    )
                    .ConfigureAwait(false);
        }

        /// <summary>
        /// Requests a storage object URN from the Data Management API for a new file in
        /// <paramref name="folderId"/>. The returned URN is used both as the OSS upload target
        /// and as the <c>storage</c> relationship when the item/version is created.
        /// </summary>
        private async Task<string> CreateStorageObjectAsync(
            string projectId,
            string folderId,
            string fileName,
            string accessToken
        )
        {
            var body = new
            {
                jsonapi = new { version = "1.0" },
                data = new
                {
                    type = "objects",
                    attributes = new { name = fileName },
                    relationships = new
                    {
                        target = new { data = new { type = "folders", id = folderId } },
                    },
                },
            };

            var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{DataManagementBase}/projects/{projectId}/storage"
            )
            {
                Content = CreateJsonApiContent(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            EnsureUploadSuccess(response, "creating the storage location");

            using var doc = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            return doc.RootElement.GetProperty("data").GetProperty("id").GetString();
        }

        /// <summary>
        /// Uploads raw bytes to an OSS object via the signed-S3 flow: request an upload URL,
        /// PUT the bytes directly to cloud storage, then finalise the upload.
        /// </summary>
        private async Task UploadBytesToOssAsync(
            string bucketKey,
            string objectKey,
            byte[] content,
            string accessToken
        )
        {
            var signRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"{OssBase}/buckets/{bucketKey}/objects/{Uri.EscapeDataString(objectKey)}/signeds3upload?parts=1"
            );
            signRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                accessToken
            );

            var signResponse = await _http.SendAsync(signRequest).ConfigureAwait(false);
            EnsureUploadSuccess(signResponse, "requesting the upload URL");

            using var signDoc = JsonDocument.Parse(
                await signResponse.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            string uploadKey = signDoc.RootElement.GetProperty("uploadKey").GetString();
            string uploadUrl = signDoc.RootElement.GetProperty("urls")[0].GetString();

            // The signed URL is pre-authorised — no Bearer header is sent (or accepted) here.
            var putRequest = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = new ByteArrayContent(content),
            };
            var putResponse = await _http.SendAsync(putRequest).ConfigureAwait(false);
            EnsureUploadSuccess(putResponse, "uploading the file");

            var completeRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{OssBase}/buckets/{bucketKey}/objects/{Uri.EscapeDataString(objectKey)}/signeds3upload"
            )
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { uploadKey }),
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            completeRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                accessToken
            );

            var completeResponse = await _http.SendAsync(completeRequest).ConfigureAwait(false);
            EnsureUploadSuccess(completeResponse, "finalising the upload");
        }

        /// <summary>
        /// Searches the top level of <paramref name="folderId"/> for a file (not a sub-folder)
        /// whose display name matches <paramref name="fileName"/>.
        /// </summary>
        /// <returns>The item ID if found, otherwise <c>null</c>.</returns>
        private async Task<string> FindItemIdInFolderAsync(
            string projectId,
            string folderId,
            string fileName,
            string accessToken
        )
        {
            var contents = await Dm(accessToken)
                .GetFolderContentsAsync(projectId, folderId)
                .ConfigureAwait(false);
            if (contents?.Data == null)
                return null;

            foreach (dynamic entry in contents.Data)
            {
                try
                {
                    string type = entry.Type?.ToString();
                    if (string.Equals(type, "folders", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string displayName = (string)entry.Attributes?.DisplayName;
                    if (string.Equals(displayName, fileName, StringComparison.OrdinalIgnoreCase))
                        return (string)entry.Id;
                }
                catch
                { /* Malformed entry from the SDK — skip and continue. */
                }
            }
            return null;
        }

        /// <summary>Creates a brand-new ACC item (with its first version) from a storage URN.</summary>
        private async Task CreateItemAsync(
            string projectId,
            string folderId,
            string fileName,
            string storageUrn,
            string accessToken
        )
        {
            var body = new
            {
                jsonapi = new { version = "1.0" },
                data = new
                {
                    type = "items",
                    attributes = new
                    {
                        displayName = fileName,
                        extension = new { type = "items:autodesk.bim360:File", version = "1.0" },
                    },
                    relationships = new
                    {
                        tip = new { data = new { type = "versions", id = "1" } },
                        parent = new { data = new { type = "folders", id = folderId } },
                    },
                },
                included = new object[]
                {
                    new
                    {
                        type = "versions",
                        id = "1",
                        attributes = new
                        {
                            name = fileName,
                            extension = new
                            {
                                type = "versions:autodesk.bim360:File",
                                version = "1.0",
                            },
                        },
                        relationships = new
                        {
                            storage = new { data = new { type = "objects", id = storageUrn } },
                        },
                    },
                },
            };

            var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{DataManagementBase}/projects/{projectId}/items"
            )
            {
                Content = CreateJsonApiContent(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            EnsureUploadSuccess(response, "creating the file");
        }

        /// <summary>Creates a new version of an existing ACC item from a storage URN.</summary>
        private async Task CreateVersionAsync(
            string projectId,
            string itemId,
            string fileName,
            string storageUrn,
            string accessToken
        )
        {
            var body = new
            {
                jsonapi = new { version = "1.0" },
                data = new
                {
                    type = "versions",
                    attributes = new
                    {
                        name = fileName,
                        extension = new { type = "versions:autodesk.bim360:File", version = "1.0" },
                    },
                    relationships = new
                    {
                        item = new { data = new { type = "items", id = itemId } },
                        storage = new { data = new { type = "objects", id = storageUrn } },
                    },
                },
            };

            var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{DataManagementBase}/projects/{projectId}/versions"
            )
            {
                Content = CreateJsonApiContent(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var response = await _http.SendAsync(request).ConfigureAwait(false);
            EnsureUploadSuccess(response, "creating the file version");
        }

        private static HttpContent CreateJsonApiContent(object body)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.api+json");
            return content;
        }

        private static void EnsureUploadSuccess(HttpResponseMessage response, string stage)
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"Failed while {stage}: {(int)response.StatusCode} ({response.ReasonPhrase}).",
                    null,
                    response.StatusCode
                );
        }

        /// <summary>
        /// Splits a storage object URN (<c>urn:adsk.objects:os.object:{bucketKey}/{objectKey}</c>)
        /// into its bucket key and object key for use with the OSS v2 API.
        /// </summary>
        private static (string bucketKey, string objectKey) ParseStorageUrn(string storageUrn)
        {
            const string prefix = "urn:adsk.objects:os.object:";
            string rest = storageUrn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? storageUrn[prefix.Length..]
                : storageUrn;
            int slash = rest.IndexOf('/');
            return (rest[..slash], rest[(slash + 1)..]);
        }

        // ── Private helpers ────────────────────────────────────────────────────────

        /// <summary>
        /// Converts a <see cref="JsonElement"/> scalar to a C# string regardless of whether
        /// the underlying JSON value is a quoted string or an unquoted number.
        /// </summary>
        /// <remarks>
        /// The ACC Document Management API returns attribute definition IDs as JSON numbers in
        /// some account configurations and as JSON strings in others. Using this helper ensures
        /// the <c>nameToId</c> / <c>idToName</c> maps handle both forms consistently.
        /// </remarks>
        private static string JsonScalarToString(JsonElement el) =>
            el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetRawText(), // GetRawText() preserves the exact numeric representation.
                _ => null,
            };

        /// <summary>
        /// Parses a Desktop Connector local file path into its ACC-meaningful components.
        /// </summary>
        /// <remarks>
        /// The local sync root can vary, but cloud-backed ACC files always contain an
        /// <c>ACCDocs</c> path segment followed by <c>{hub}\{project}\{folder…}\{file}</c>.
        /// This method locates that root segment dynamically rather than assuming a fixed
        /// absolute path prefix.
        /// </remarks>
        /// <param name="localPath">Absolute local file path to parse.</param>
        /// <returns>
        /// A tuple of <c>(hubName, projectName, folderPath, fileName)</c>. All four values are
        /// <c>null</c> if <paramref name="localPath"/> does not match the expected structure.
        /// </returns>
        private static (
            string hubName,
            string projectName,
            string[] folderPath,
            string fileName
        ) ParseDesktopConnectorPath(string localPath)
        {
            if (string.IsNullOrEmpty(localPath))
                return (null, null, null, null);

            var segments = localPath.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries
            );

            int accDocsIndex = Array.FindIndex(
                segments,
                segment => string.Equals(segment, "ACCDocs", StringComparison.OrdinalIgnoreCase)
            );

            // Required minimum shape from the ACCDocs root onward: ACCDocs\hub\project\[folders]\file.
            if (accDocsIndex < 0 || segments.Length - accDocsIndex < 4)
                return (null, null, null, null);

            string hubName = segments[accDocsIndex + 1];
            string projectName = segments[accDocsIndex + 2];
            string fileName = segments[^1];

            int folderStartIndex = accDocsIndex + 3;
            string[] folderPath =
                folderStartIndex < segments.Length - 1
                    ? segments[folderStartIndex..^1]
                    : Array.Empty<string>();

            return (hubName, projectName, folderPath, fileName);
        }

        /// <summary>
        /// Strips the <c>"b."</c> prefix from an ACC project ID if present.
        /// </summary>
        /// <remarks>
        /// The Data Management SDK and the Data Management REST API return project IDs with a
        /// <c>"b."</c> prefix (e.g. <c>b.7f3a…</c>). The BIM 360 Document Management API
        /// rejects this prefix and requires the bare GUID — always call this method before
        /// using a project ID in a Document Management URL.
        /// </remarks>
        private static string StripBPrefix(string id) =>
            id.StartsWith("b.", StringComparison.OrdinalIgnoreCase) ? id.Substring(2) : id;

        /// <summary>
        /// Finds the first item in <paramref name="items"/> whose name, as returned by
        /// <paramref name="nameSelector"/>, matches <paramref name="target"/>.
        /// </summary>
        /// <remarks>
        /// Matching is performed in two passes:
        /// <list type="number">
        ///   <item><description>Exact case-insensitive match.</description></item>
        ///   <item><description>
        ///     Normalised match — both strings are trimmed and internal whitespace is collapsed
        ///     to a single space. This handles ACC project names that contain non-breaking spaces
        ///     or extra spaces as copied from the web UI.
        ///   </description></item>
        /// </list>
        /// </remarks>
        /// <typeparam name="T">The item type.</typeparam>
        /// <param name="items">The collection to search.</param>
        /// <param name="nameSelector">Function that extracts the display name from an item.</param>
        /// <param name="target">The name to search for.</param>
        /// <returns>The first matching item, or <c>null</c> if not found.</returns>
        private static T FindByName<T>(
            IEnumerable<T> items,
            Func<T, string> nameSelector,
            string target
        )
            where T : class
        {
            if (items == null || target == null)
                return null;
            var list = items.ToList();

            // Pass 1 — exact case-insensitive match.
            var hit = list.FirstOrDefault(x =>
                string.Equals(nameSelector(x), target, StringComparison.OrdinalIgnoreCase)
            );
            if (hit != null)
                return hit;

            // Pass 2 — normalised match: trim outer whitespace and collapse internal runs.
            static string Normalise(string s) =>
                s == null
                    ? null
                    : System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"\s+", " ");

            string normTarget = Normalise(target);
            return list.FirstOrDefault(x =>
                string.Equals(
                    Normalise(nameSelector(x)),
                    normTarget,
                    StringComparison.OrdinalIgnoreCase
                )
            );
        }
    }
}
