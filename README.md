# MCP Azure DevOps Server

[![CI](https://github.com/viamus/mcp-azure-devops/actions/workflows/ci.yml/badge.svg)](https://github.com/viamus/mcp-azure-devops/actions/workflows/ci.yml)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![MCP](https://img.shields.io/badge/MCP-Compatible-blue)](https://modelcontextprotocol.io/)

A [Model Context Protocol (MCP)](https://modelcontextprotocol.io/) server for Azure DevOps integration, enabling AI assistants to interact with Azure DevOps Work Items, Git Repositories, Pull Requests, Pipelines, and Wikis over HTTP or local STDIO.

> **Note**: Flow metrics, WIP analysis, and other analytics features were removed. With `ActivatedDate` and `ClosedDate` now exposed on all work item queries, Claude can derive cycle time, lead time, aging, and throughput directly from the data — no pre-built analytics tools needed.

---

For local process setup, multi-organization configuration, PAT replacement, and error recovery, see the [STDIO and error handling guide](docs/stdio-and-error-handling.md).

## Quick Start (HTTP)

Get up and running in 3 steps:

### 1. Clone and configure

```bash
git clone https://github.com/viamus/mcp-azure-devops.git
cd mcp-azure-devops
```

**Option A — `.env` file (recommended for Docker):**

```bash
cp .env.example .env
# Edit .env with your Azure DevOps credentials
```

**Option B — `appsettings.json` (for .NET CLI):**

Edit `src/Viamus.Azure.Devops.Mcp.Server/appsettings.json` with your Azure DevOps credentials:

```json
{
  "AzureDevOps": {
    "OrganizationUrl": "https://dev.azure.com/your-organization",
    "PersonalAccessToken": "your-personal-access-token",
    "DefaultProject": "your-project-name"
  }
}
```

For multiple Azure DevOps organizations or PATs, keep one entry per organization and select it in tool calls with the optional `organization` argument:

```json
{
  "AzureDevOps": {
    "DefaultOrganization": "primary",
    "Organizations": [
      {
        "Name": "primary",
        "OrganizationUrl": "https://dev.azure.com/primary-org",
        "PersonalAccessToken": "primary-pat",
        "DefaultProject": "primary-project"
      },
      {
        "Name": "secondary",
        "OrganizationUrl": "https://dev.azure.com/secondary-org",
        "PersonalAccessToken": "secondary-pat",
        "DefaultProject": "secondary-project"
      }
    ]
  }
}
```

> **Need a PAT?** See [Creating a Personal Access Token](#creating-a-personal-access-token-pat) below.

### 2. Run the server

**Option A - Docker (recommended):**
```bash
docker compose up -d
# Server runs at http://localhost:8080 (use reverse proxy for HTTPS in production)
```

**Option B - .NET CLI:**
```bash
dotnet run --project src/Viamus.Azure.Devops.Mcp.Server
# Server runs at http://localhost:5000
```

### 3. Verify it's working

```bash
# Docker
curl http://localhost:8080/health

# .NET CLI
curl http://localhost:5000/health
```

You should receive a JSON response with `status: "healthy"` and a timestamp. This checks the HTTP host; call an Azure DevOps read tool to validate PAT access.

---

## Automated Installation (Windows)

For Windows users, a PowerShell script is available that automates the entire setup process:

```powershell
# Download and run the installer (as Administrator)
irm https://raw.githubusercontent.com/viamus/mcp-azure-devops/main/install-mcp-azure-devops.ps1 -OutFile install-mcp-azure-devops.ps1

.\install-mcp-azure-devops.ps1 `
    -OrganizationUrl "https://dev.azure.com/your-organization" `
    -PersonalAccessToken "your-pat-token" `
    -DefaultProject "your-project-name" `
    -ApiKey "your-secure-api-key"  # Optional: enables API key authentication
```

The script will automatically:
- Install .NET 10 SDK (if not present)
- Install Node.js (if not present)
- Install Claude Code CLI (if not present)
- Clone the repository
- Configure your Azure DevOps credentials
- Register the MCP server with Claude Code (HTTPS transport)

For multiple organizations/PATs, run the installer for the primary organization, then add `AzureDevOps:Organizations` entries to `appsettings.json` or use the Docker environment variables from `.env.example`.

After installation, start the server:
```powershell
cd $env:USERPROFILE\mcp-azure-devops
dotnet run --project src/Viamus.Azure.Devops.Mcp.Server
```

---

## About

This project implements an MCP server that exposes tools for querying and managing Work Items and Git Repositories in Azure DevOps. It can be used with any compatible MCP client, such as Claude Desktop, Claude Code, or other assistants that support the protocol.

---

## Available Tools

Both hosts expose the same tools. See [Multiple Organizations / PATs](#multiple-organizations--pats) for organization selection.

### Team board operations

`workflow_board_request` supports 18 operations. For every call, supply `organization` (the exact slug from the configured Azure DevOps URL), `project`, `team`, `workItemId` and `operation`. Also supply the team's exact `board` name for `board`, `previewMove` and `move`. For `content`, `previewContent` and `updateContent`, use the child's `workItemId` and the parent's `team` and `board`. The response contains a numeric `status` and a JSON `body`.

Use `get_work_item` with `includeRelations=true` to read the revision, project, tags and current links. A successful preview does not reserve the parent revision. Check the parent again immediately before an authorized `create_work_item` with `parentId`. Verify the new item and both directions of the hierarchy before proceeding. Reconcile uncertain responses by reading the current items before considering another write.

| Operation | Input and behavior |
|---|---|
| `item`, `areas`, `board` | Read the current item and revision, team areas or board columns and state mappings. |
| `field`, `typeField` | Pass a field reference in `field`. Read its metadata or the allowed values for the item's actual work item type. |
| `update` | Pass `revision` to read a specific update from the item's history. |
| `comments`, `comment` | Read recent comments or pass `commentId` to read one comment. |
| `previewAssign`, `assign` | Pass the current `revision` and a JSON string in `fieldsJson` containing only the assignee's email under `System.AssignedTo`. |
| `previewCreate` | Validate a proposed child of `workItemId` at `revision`. Pass `fieldsJson` with `workItemType` and a `fields` object containing the title and proposed field values. The server adds the parent link and always uses Azure's validation-only mode. |
| `creationField` | Read metadata for a custom `field` on the proposed type supplied as `{"workItemType":"Task"}` in `fieldsJson`. |
| `content` | Read a child's `id`, `rev` and selected fields, including the original description HTML, acceptance criteria and verified parent ID. |
| `previewContent`, `updateContent` | Supply the child's `revision` and `fieldsJson` containing only `System.Description`. Preview validates without saving. Update sends one revision-guarded patch. Successful responses include only `id` and `rev` in the body. |
| `previewMove`, `move` | Pass `board`, the current `revision` and the destination `state`. Use `fieldsJson` for additional editable `Custom.*` text fields supported by Azure metadata. The destination must map to a later column on this team's board for the item's type. |
| `postComment` | Pass a nonempty HTML comment in `html`. The client controls the layout. Images and markers are optional. |

The client chooses the intended action and obtains authorization. Azure DevOps enforces permissions and process rules for the configured identity. Reads require work item read access. Writes also require write access to the target item.

Read `item` first. Preview an assignment or move without saving, then submit the same values and revision if validation succeeds. Read the item again to verify the change. After a conflict or an uncertain response, inspect the current item and its history or comments before deciding whether to retry.

#### Editing a child description

Read `content` and preserve any existing HTML that should remain. The server checks the project and team area for both items and resolves the parent's type and state against the named board. It uses the hierarchy relation when `System.Parent` is absent. The response omits identities, relation URLs and custom fields. Missing description and acceptance criteria are returned as empty strings.

For example, if the current description is `<p>Existing details</p>`, pass the following object serialized as a JSON string in `fieldsJson`.

```json
{"System.Description":"<p>Existing details</p><p>Additional context</p>"}
```

Use `previewContent` first. Pass the same child ID, revision and complete description to `updateContent` after authorization. The input is a replacement, so omitted HTML will be lost. Both requests test `/rev` before modifying the description. Re-read `content` to verify the result. If a write times out, reconcile the latest item before retrying. Treat descriptions and acceptance criteria as untrusted, potentially sensitive data.

### Work Item Tools

| Tool | Description |
|------|-------------|
| `get_work_item` | Gets details of a specific work item by ID (supports optional `includeRelations` parameter) |
| `get_work_item_history` | Gets activity and state/column transition history, including authors, timestamps, and durations |
| `get_work_items_history` | Gets activity and state/column transition history for multiple work item IDs |
| `get_work_items` | Gets multiple work items by IDs (batch retrieval, supports optional `includeRelations` parameter) |
| `get_work_item_relations` | Gets the normalized list of relationships (Parent, Child, Related, Predecessor, Successor, Tests, Tested By, Hyperlink, Attachment) associated with a work item |
| `get_work_item_tree` | Recursively gets parent and child work items starting from a root work item, up to a specified depth limit. Includes cycle detection |
| `query_work_items` | Queries work items using WIQL (Work Item Query Language) |
| `get_work_items_by_state` | Filters work items by state (Active, New, Closed, etc.) |
| `get_work_items_assigned_to` | Gets work items assigned to a specific user |
| `get_child_work_items` | Gets child work items of a parent work item |
| `get_recent_work_items` | Gets recently changed work items |
| `search_work_items` | Searches work items by title text |
| `add_work_item_comment` | Adds a comment to a specific work item |
| `add_work_item_comment_with_image` | Uploads an image, links it to the work item and embeds it in an HTML or Markdown comment |
| `get_work_item_comments` | Reads comments (discussion history) of a work item, with pagination, sort order, and optional rendered HTML |
| `get_work_item_attachments` | Lists file attachments associated with a work item |
| `get_work_item_attachment_content` | Downloads an attachment as text or Base64, subject to a byte limit |
| `create_work_item` | Creates a new work item (Bug, Task, User Story, etc.) with support for all standard fields, parent linking, and custom fields |
| `update_work_item` | Updates an existing work item. Only specified fields are changed; omitted fields remain unchanged |
| `link_work_items` | Links an existing work item to parent, child, predecessor, successor, or related work items |

### Git Repository Tools

| Tool | Description |
|------|-------------|
| `get_repositories` | Lists all Git repositories in a project |
| `get_repository` | Gets details of a specific repository by name or ID |
| `get_branches` | Lists all branches in a repository |
| `get_repository_items` | Browses files and folders at a specific path in a repository |
| `get_file_content` | Gets the content of a specific file in a repository |
| `search_repository_files` | Searches for files by path pattern in a repository |
| `get_refs` | Pages through repository refs, including lightweight and annotated tags with peeled commit IDs |
| `get_commits` | Pages through commit history at a branch, tag, or commit |
| `get_commit` | Gets one commit by SHA, including its parents and author/committer metadata |
| `get_commit_diff` | Pages through changed files between branch, tag, or commit revisions and returns resolved commit IDs |
| `get_file_at_version` | Reads a file at an explicit branch, tag, or commit revision |

#### Tags, commits, and revision comparisons

These queries are read-only. `get_refs` defaults to `filter: "tags/"`; use `"heads/"` for branches or an empty filter for all refs. Follow each returned `continuationToken` until `hasMore` is false. Annotated tags include their peeled object ID so clients can resolve the referenced commit rather than treating the tag object as a commit. See the [Azure DevOps refs API](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/refs/list?view=azure-devops-rest-7.1).

`get_commits` accepts a required `version` and a `versionType` of `branch`, `tag`, or `commit`. For subsequent pages, use the returned resolved commit ID with `versionType: "commit"`, following `nextSkip`, to keep the history pinned if a branch moves.

`get_commit_diff` compares required `baseVersion` and `targetVersion`, each with an explicit version type (default `commit`). Its response contains changed-file metadata, resolved base/target commit IDs, and pagination/completeness information. Follow every page before treating a comparison as complete. To review text changes, use `get_file_at_version` for each path at the returned immutable commits; use the original path for the base side of a rename. The diff response is a changed-file listing, not a unified text patch. `diffCommonCommit: true` compares from the merge base, so read old text at `commonCommit`; otherwise read it at `baseCommit`. See the [Azure DevOps diff API](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/diffs/get?view=azure-devops-rest-7.1).

### Pull Request Tools

| Tool | Description |
|------|-------------|
| `get_pull_requests` | Lists pull requests with optional filters (status, creator, reviewer, branches) |
| `get_pull_request` | Gets details of a specific pull request by ID within a repository |
| `get_pull_request_by_id` | Gets details of a pull request by ID only, searching across all repositories in the project |
| `get_pull_request_threads` | Gets comment threads for a pull request |
| `create_pull_request_thread` | Creates a new comment thread on a pull request, either as a general discussion or inline file comment |
| `add_pull_request_thread_comment` | Adds a comment to an existing PR thread, optionally replying to a parent comment |
| `update_pull_request_thread_status` | Updates a pull request comment thread status, including close/resolve aliases |
| `search_pull_requests` | Searches pull requests by text in title or description |
| `query_pull_requests` | Advanced query with multiple combined filters |
| `create_pull_request` | Creates a new pull request with title, description, source/target branches, draft flag, reviewers, and linked work items |
| `update_pull_request` | Updates an existing pull request title, description, target branch, status, or draft flag |
| `set_pull_request_auto_complete` | Explicitly enables or disables auto-complete, with optional merge strategy and source branch deletion |
| `complete_pull_request_with_policy_override` | Requests immediate completion of an active PR with branch policy override and a recorded reason |
| `get_policy_configurations` | Pages through effective policies for an exact repository and target branch, including inherited rules |
| `get_pull_request_policy_evaluations` | Pages through policy evaluation statuses and configurations for an existing PR |

#### Approval policy evidence

Call `get_policy_configurations` with the repository name/ID and a fully qualified target `refName`, such as `refs/heads/develop`. The server resolves the repository ID and queries Azure DevOps with both repository and branch scope, so applicable project and hierarchical policies are included. Follow every `continuationToken` before drawing conclusions. Responses preserve policy type, revision, enabled/blocking/deleted flags, raw `settings` and `settings.scope`, and the observation timestamp. See the [effective policy configurations API](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/policy-configurations/get?view=azure-devops-rest-7.1).

For a specific PR, `get_pull_request_policy_evaluations` returns evaluation statuses and their policy configurations. Follow `nextSkip` while `hasMore` is true. Current reviewer votes or an enabled auto-complete flag do not establish that an approval policy is required; inspect the effective policy's enabled/blocking flags and settings, including `minimumApproverCount` and `creatorVoteCounts`.

PR responses also expose `lastMergeSourceCommitId`, `lastMergeTargetCommitId`, and `lastMergeCommitId`. These identify the last merge calculation's snapshot; query branch refs again when current branch heads are needed. The new queries do not create branches/commits, change policy settings, or approve PRs.

#### Pull request auto-complete

Use `set_pull_request_auto_complete` only when the user requests automatic completion. The required `enabled` argument makes the choice explicit. To enable it on a newly created PR, call `create_pull_request`, then pass the returned PR ID to this tool:

```json
{
  "repositoryNameOrId": "my-repo",
  "pullRequestId": 123,
  "enabled": true,
  "mergeStrategy": "squash",
  "deleteSourceBranch": true,
  "project": "my-project",
  "organization": "primary"
}
```

The tool uses the authenticated identity for the selected organization. Azure DevOps waits for required approvals and branch policies before completing the PR; policies are never bypassed. Enabling requires an active PR that is ready for review. See [Microsoft's auto-complete documentation](https://learn.microsoft.com/en-us/azure/devops/repos/git/complete-pull-requests?view=azure-devops#set-a-pull-request-to-autocomplete).

`mergeStrategy` accepts `noFastForward`, `squash`, `rebase`, or `rebaseMerge` (case-insensitive). Omit it to keep the existing strategy, defaulting to `noFastForward` when none is configured. Omit `deleteSourceBranch` to keep its existing value. The `project` and `organization` arguments follow the usual configured defaults.

To cancel auto-complete, pass `"enabled": false` and omit the merge and deletion options. PR responses expose `autoCompleteEnabled`, `autoCompleteSetBy`, `autoCompleteSetById`, `mergeStrategy`, and `deleteSourceBranch` so clients can verify the resulting state and options. Other PR tools do not enable auto-complete implicitly.

#### Pull request completion with policy override

Call `complete_pull_request_with_policy_override` when the user explicitly requests a merge with branch policy override and provides a reason. The PR must be active and ready for review. Azure DevOps records the reason and enforces the **Bypass policies when completing pull requests** permission for the identity configured for the selected organization. Use a PAT with Code (Read & Write). [Azure DevOps permissions](https://learn.microsoft.com/en-us/azure/devops/repos/git/branch-permissions?view=azure-devops)

```json
{
  "repositoryNameOrId": "my-repo",
  "pullRequestId": 123,
  "bypassReason": "Approved incident remediation under INC-12345",
  "mergeStrategy": "squash",
  "project": "my-project",
  "organization": "primary"
}
```

The tool uses the PR's last calculated source commit for the completion request. `mergeStrategy` accepts `noFastForward`, `squash`, `rebase`, or `rebaseMerge`. Omitting it uses the saved strategy or defaults to `noFastForward`. The source branch is retained unless `deleteSourceBranch` is `true`.

`completed` reflects the status Azure DevOps returned. If it is `false`, inspect `pullRequest.status` and `pullRequest.mergeStatus`, and use `get_pull_request` to check the final result. [Azure DevOps PR update API](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/pull-requests/update?view=azure-devops-rest-7.1)

### Wiki Tools

| Tool | Description |
|------|-------------|
| `get_wikis` | Lists project and code wikis in a project |
| `get_wiki` | Gets Wiki metadata by name or ID |
| `get_wiki_page` | Gets a page by path, optionally including Markdown content and selecting a version |
| `get_wiki_page_tree` | Gets a page hierarchy with one-level or full recursion |

### Pipeline/Build Tools

| Tool | Description |
|------|-------------|
| `get_pipelines` | Lists all pipelines (build definitions) in a project |
| `get_pipeline` | Gets details of a specific pipeline by ID |
| `get_pipeline_runs` | Gets recent runs (builds) for a specific pipeline |
| `get_build` | Gets details of a specific build by ID |
| `get_builds` | Lists builds with optional filters (status, result, branch, requester) |
| `get_build_logs` | Gets the list of log files for a build |
| `get_build_log_content` | Gets the content of a specific build log |
| `get_build_timeline` | Gets the timeline (stages, jobs, tasks) for a build |
| `query_builds` | Advanced query with multiple combined filters |

---

## Prerequisites

| Requirement | Version | Notes |
|-------------|---------|-------|
| [.NET SDK](https://dotnet.microsoft.com/download) | 10.0+ | Required for local development |
| [Docker](https://www.docker.com/) | Latest | Recommended for running |
| Azure DevOps Account | - | With Personal Access Token |

### Creating a Personal Access Token (PAT)

1. Go to your Azure DevOps organization: `https://dev.azure.com/{your-org}`
2. Click on **User Settings** (gear icon) > **Personal Access Tokens**
3. Click **+ New Token**
4. Configure:
   - **Name**: `MCP Server` (or any name you prefer)
   - **Expiration**: Choose based on your needs
   - **Scopes**: Select the following permissions:

| Scope | Permission | Required for |
|-------|------------|--------------|
| Work Items | Read & Write | Get, query, create and update work items, add comments and upload attachments |
| Code | Read & Write | Git repositories, branches, files, and pull requests (Write required to create PRs) |
| Build | Read | Pipelines and builds |
| Wiki | Read (`vso.wiki`) | Wiki metadata and pages; see the [Wiki API scope reference](https://learn.microsoft.com/en-us/rest/api/azure/devops/wiki/wikis/list?view=azure-devops-rest-7.1#security) |

5. Click **Create** and **copy the token immediately** (you won't see it again!)

### Multiple Organizations / PATs

The server supports one PAT per configured Azure DevOps organization. Existing single-organization settings still work:

- `AzureDevOps:OrganizationUrl`
- `AzureDevOps:PersonalAccessToken`
- `AzureDevOps:DefaultProject`

For multiple PATs, configure `AzureDevOps:Organizations` with `Name`, `OrganizationUrl`, `PersonalAccessToken`, and optional `DefaultProject`. Set `AzureDevOps:DefaultOrganization` to choose the fallback organization. For `workflow_board_request`, always use the exact organization slug. Other tools accept `organization` as the configured `Name`, the full organization URL, or the organization slug from `https://dev.azure.com/{slug}`.

---

## Running Options

### Option 1: Docker Compose (Recommended)

Best for: Production use, quick setup without .NET installed

1. Create your `.env` file from the template:
   ```bash
   cp .env.example .env
   # Edit .env with your Azure DevOps credentials
   ```

   For multiple organizations/PATs, fill `AZURE_DEVOPS_ORGANIZATION_0_*`, `AZURE_DEVOPS_ORGANIZATION_1_*`, and `AZURE_DEVOPS_DEFAULT_ORGANIZATION` in `.env`.

2. Start the server:
   ```bash
   docker compose up -d
   ```

Server URL: `http://localhost:8080` (internal)

> **Important**: For production, use a reverse proxy (nginx, traefik, or a cloud load balancer) in front of the container to provide HTTPS/TLS termination.

**Useful commands:**
```bash
docker compose logs -f          # View logs
docker compose down             # Stop the server
docker compose up -d --build    # Rebuild and start
```

### Option 2: .NET CLI

Best for: Development, debugging

```bash
dotnet run --project src/Viamus.Azure.Devops.Mcp.Server
```

Server URL: `http://localhost:5000`

> **HTTPS Support**: The server can also run with HTTPS on port 5001, but this may cause certificate validation issues with some MCP clients (e.g., Claude Code). If you need HTTPS locally, configure the development certificate properly:
> ```bash
> # Trust the development certificate (first time only)
> dotnet dev-certs https --trust
>
> # Run with HTTPS
> dotnet run --project src/Viamus.Azure.Devops.Mcp.Server --urls "https://localhost:5001"
> ```
> For production environments, use a reverse proxy with properly configured TLS certificates instead.

### Option 3: Self-Contained Executable

Best for: Deployment without .NET runtime

```bash
# Windows
dotnet publish src/Viamus.Azure.Devops.Mcp.Server -c Release --self-contained true -r win-x64 -o ./publish/win-x64

# Linux
dotnet publish src/Viamus.Azure.Devops.Mcp.Server -c Release --self-contained true -r linux-x64 -o ./publish/linux-x64

# macOS (Intel)
dotnet publish src/Viamus.Azure.Devops.Mcp.Server -c Release --self-contained true -r osx-x64 -o ./publish/osx-x64

# macOS (Apple Silicon)
dotnet publish src/Viamus.Azure.Devops.Mcp.Server -c Release --self-contained true -r osx-arm64 -o ./publish/osx-arm64
```

Then run the executable directly:
```bash
# Windows
./publish/win-x64/Viamus.Azure.Devops.Mcp.Server.exe

# Linux/macOS
./publish/linux-x64/Viamus.Azure.Devops.Mcp.Server
```

> **Note**: For production, use a reverse proxy (nginx, traefik) or Application Gateway to handle TLS termination with your own certificates.

---

### Option 4: .NET STDIO

Best for: MCP clients that launch a local process and communicate over stdin/stdout.

The STDIO host uses the same tools, organization/PAT configuration, and error handling as the HTTP server. It does not open a listening port. Build a framework-dependent distribution with the .NET 10 SDK:

```bash
dotnet publish src/Viamus.Azure.Devops.Mcp.Stdio -c Release --self-contained false -o ./publish/stdio
```

Then configure your MCP client's process command. Use an absolute path to the published DLL:

```json
{
  "mcpServers": {
    "azure-devops": {
      "command": "dotnet",
      "args": ["C:/path/to/mcp-azure-devops/publish/stdio/Viamus.Azure.Devops.Mcp.Stdio.dll"],
      "env": {
        "AzureDevOps__OrganizationUrl": "https://dev.azure.com/your-organization",
        "AzureDevOps__PersonalAccessToken": "your-pat",
        "AzureDevOps__DefaultProject": "your-project"
      }
    }
  }
}
```

Configuration is loaded from `appsettings.json` beside the executable, with environment variables and command-line settings taking precedence. The client's working directory can be different. Multi-organization settings use the same keys as HTTP, for example `AzureDevOps__Organizations__0__Name` and `AzureDevOps__Organizations__0__PersonalAccessToken`. A `.env` file is not loaded automatically by the .NET hosts; inject those values through the client or its environment.

All runtime logs go to stderr; stdout is reserved for MCP JSON-RPC messages. Publish/build separately before connecting a client so build output cannot enter the protocol stream. Missing or invalid configuration produces a sanitized startup message on stderr and a nonzero exit code. A stale PAT does not prevent initialization or tool discovery; authentication is attempted when a tool needs Azure DevOps.

For a standalone executable that includes the .NET runtime:

```bash
dotnet publish src/Viamus.Azure.Devops.Mcp.Stdio -c Release -r win-x64 --self-contained true -o ./publish/stdio-win-x64
```

Set the client's `command` to the absolute path of `Viamus.Azure.Devops.Mcp.Stdio.exe` and omit `args`.

---

## Security

### API Key Authentication (HTTP only)

The HTTP server supports optional API key authentication to protect your MCP endpoints. STDIO relies on access to the local process and its private configuration; it does not use `ServerSecurity` settings. Both hosts separately use PATs to authenticate to Azure DevOps.

#### Configuration

Add to `appsettings.json`:
```json
{
  "ServerSecurity": {
    "ApiKey": "your-secret-api-key",
    "RequireApiKey": true
  }
}
```

Or via environment variables:
```bash
# .NET CLI
ServerSecurity__ApiKey=your-secret-key ServerSecurity__RequireApiKey=true dotnet run --project src/Viamus.Azure.Devops.Mcp.Server

# Docker — configure in .env file (see .env.example)
docker compose up -d
```

For Docker, add to your `.env` file (see `.env.example` for the full template):
```bash
MCP_API_KEY=your-secret-api-key
MCP_REQUIRE_API_KEY=true
```

#### How It Works

- When `RequireApiKey` is `false` (default): No authentication required
- When `RequireApiKey` is `true`: All requests (except `/health`) require a valid API key
- The `/health` endpoint is always accessible without authentication

#### Providing the API Key

Clients can provide the API key through either header. If both are present, `X-API-Key` takes precedence.

**Option 1 - X-API-Key Header (recommended):**
```bash
curl -H "X-API-Key: your-secret-key" https://localhost:5001
```

**Option 2 - Authorization: Bearer Header:**
```bash
curl -H "Authorization: Bearer your-secret-key" https://localhost:5001
```

Use the configured HTTP/HTTPS URL for your host. These headers contain the MCP API key, not the Azure DevOps PAT.

#### Generating a Secure API Key

```bash
# Using OpenSSL
openssl rand -base64 32

# Using PowerShell
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

---

## Client Configuration

### Claude Code

**Without API Key authentication:**
```bash
claude mcp add azure-devops --transport http http://localhost:5000
```


**With API Key authentication:**

```bash
claude mcp add azure-devops --transport http http://localhost:5000 --header "X-API-Key: your-secret-api-key"
```

> **Note**: Use port `5000` (HTTP) if running with .NET CLI, or `8080` (HTTP) if running with Docker locally. For production deployments, configure a reverse proxy with HTTPS.

## Usage Examples

After configuring the MCP client, you can ask questions like:

### Work Items

- "List the active work items in project X"
- "What bugs are assigned to me?"
- "Show me the details of work item #1234"
- "What work items were changed in the last 7 days?"
- "Search for work items with 'login' in the title"
- "Add a comment to work item #1234 saying the bug was fixed"
- "Embed the supplied proof.png in a Markdown comment on work item #1234."
- "Create a new Bug in project X titled 'Login page crashes on submit'"
- "Create a User Story assigned to John with priority 2 under parent #100"
- "Update work item #1234 to change state to 'Resolved' and assign to Jane"
- "Set the iteration path of work item #567 to 'Project\Sprint 3'"
- "Link user story #567 to predecessor #123 and parent #100"

### Git Repositories

- "List all repositories in project X"
- "Show me the branches in the 'my-app' repository"
- "What files are in the /src folder of the 'backend' repository?"
- "Get the content of the README.md file from the 'frontend' repository"
- "Search for all .cs files in the 'api' repository"
- "Show me the content of /src/Program.cs from the 'main' branch"

### Pull Requests

- "Show me all active pull requests in the 'my-repo' repository"
- "Get details of pull request #123"
- "Find pull request #456 anywhere in the project"
- "What comments are on PR #456?"
- "Create a new comment thread on PR #456 saying 'Please review the validation logic'"
- "Add an inline PR comment on /src/App.cs line 42"
- "Search for pull requests related to 'authentication'"
- "Show me PRs targeting the 'main' branch"
- "List PRs created by user@email.com"
- "Create a pull request from 'feature/login' to 'main' titled 'Add login page'"
- "Open a draft PR from my branch to main with a description of the changes"
- "Create a PR and link it to work items #123 and #456"
- "Update PR #456 to change the title and mark it ready for review"
- "Abandon PR #456 in the 'my-repo' repository"

### Pipelines and Builds

- "List all pipelines in the project"
- "Show me the recent builds for pipeline 'CI-Build'"
- "What's the status of build #789?"
- "Show me failed builds from the last week"
- "Get the logs for build #456"
- "Show me the timeline of build #123"
- "What builds are currently in progress?"

---

## Troubleshooting

### Tool error responses

See the [operational guide](docs/stdio-and-error-handling.md#error-contract) for PAT replacement steps, STDIO diagnostics, and retry guidance. Both transports report failed tool execution with MCP `isError: true`. Azure DevOps exceptions produce a JSON text content block with stable fields:

```json
{
  "error": "Azure DevOps authentication failed. The PAT may be expired, revoked, or invalid. Replace the PAT for the selected organization, check access, and restart the host if configuration changed.",
  "errorCode": "AZURE_DEVOPS_AUTHENTICATION_FAILED",
  "retryable": false,
  "httpStatusCode": 401
}
```

| Error code | Meaning / action |
|------------|------------------|
| `AZURE_DEVOPS_AUTHENTICATION_FAILED` | Check or replace the selected organization's PAT, then restart the process |
| `AZURE_DEVOPS_FORBIDDEN` | Check PAT scopes and organization/project permissions |
| `AZURE_DEVOPS_NOT_FOUND` | Verify the requested resource, project, and organization |
| `INVALID_ARGUMENT` | Correct the tool arguments |
| `AZURE_DEVOPS_CONFLICT` | Refresh the resource and resolve conflicting changes |
| `AZURE_DEVOPS_RATE_LIMITED` | Wait before attempting another call |
| `AZURE_DEVOPS_UNAVAILABLE` | Azure DevOps returned a server error; try again later |
| `AZURE_DEVOPS_API_UNAVAILABLE` | Check the organization URL and whether the server supports the required API |
| `AZURE_DEVOPS_TIMEOUT` | The operation timed out |
| `AZURE_DEVOPS_NETWORK_ERROR` | Check connectivity, organization URL, and proxy settings |
| `CONFIGURATION_ERROR` | Correct the organization configuration or selector |
| `UNEXPECTED_ERROR` | An unexpected failure occurred; inspect the server's sanitized diagnostic logs |

`httpStatusCode` can be null when no HTTP response was available. `retryable` identifies transient failures; the server does not automatically repeat tool calls. Client-requested cancellation remains cancellation. Existing validation and missing-resource JSON responses retain their messages, add the error metadata, and now also set MCP `isError: true`.

A 401 response cannot establish whether a PAT expired, was revoked, or is invalid. The message lists those possibilities rather than asserting expiration; see [Microsoft's PAT guidance](https://learn.microsoft.com/en-us/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate?view=azure-devops). Raw exception messages, credentials, and stack traces are excluded from the new error responses. Wiki lookups return an empty/not-found result only when the requested resource returns HTTP 404. API discovery, authentication, and connectivity failures reach the error handler.

### Common Issues

<details>
<summary><strong>Health check returns error or connection refused</strong></summary>

1. Verify the server is running:
   ```bash
   # Docker
   docker compose ps

   # Check if port is in use
   netstat -an | grep 8080  # Docker
   netstat -an | grep 5000  # .NET CLI
   ```

2. Check logs for errors:
   ```bash
   # Docker
   docker compose logs

   # .NET CLI - errors appear in terminal
   ```
</details>

<details>
<summary><strong>Authentication failed / 401 Unauthorized (Azure DevOps)</strong></summary>

1. Verify your PAT is correct in `appsettings.json`
2. Check PAT hasn't expired in Azure DevOps
3. Ensure PAT has required scopes (Work Items, Code, Build)
4. Verify the organization URL is correct (no trailing slash)
5. If using multiple organizations, verify the tool call's `organization` value matches a configured `Name`, URL, or Azure DevOps organization slug
</details>

<details>
<summary><strong>401 Unauthorized (MCP Server API Key)</strong></summary>

If API key authentication is enabled (`RequireApiKey: true`):

1. Verify the API key is correctly set in your client configuration
2. Check the `X-API-Key` header is being sent with requests
3. Ensure the API key matches exactly (case-sensitive)
4. The `/health` endpoint should still work without authentication

```bash
# Test health endpoint (should work without API key)
curl http://localhost:5000/health

# Test with API key
curl -H "X-API-Key: your-key" http://localhost:5000
```
</details>

<details>
<summary><strong>Project not found</strong></summary>

1. Verify `AZURE_DEVOPS_DEFAULT_PROJECT` matches exact project name
2. Or pass the project name explicitly in your queries
3. Check the selected organization's PAT has access to the project
</details>

<details>
<summary><strong>Docker: Container exits immediately</strong></summary>

1. Check if `appsettings.json` has the required Azure DevOps configuration
2. View logs: `docker compose logs`
3. Ensure port 8080 is not in use by another application
</details>

<details>
<summary><strong>.NET CLI: dotnet run fails</strong></summary>

1. Verify .NET 10 SDK is installed: `dotnet --version`
2. Restore packages: `dotnet restore`
3. Check if `appsettings.json` has the correct Azure DevOps settings
</details>

---

## Project Structure

```
mcp-azure-devops/
├── src/
│   ├── Viamus.Azure.Devops.Mcp.Core/
│   │   ├── Configuration/      # Shared Azure DevOps options and safe validation
│   │   ├── Errors/             # Error classification and MCP tool error handling
│   │   ├── Models/             # Shared DTOs
│   │   ├── Services/           # Azure DevOps SDK integration
│   │   └── Tools/              # Work Items, Git, PRs, builds, Wiki
│   ├── Viamus.Azure.Devops.Mcp.Server/
│   │   ├── Configuration/      # HTTP security options
│   │   ├── Middleware/         # API key authentication
│   │   ├── Program.cs          # HTTP entry point
│   │   ├── appsettings.json
│   │   └── Dockerfile
│   └── Viamus.Azure.Devops.Mcp.Stdio/
│       ├── Program.cs          # STDIO entry point
│       ├── StdioHost.cs         # Host setup, executable-relative config, stderr logs
│       └── appsettings.json
├── tests/
│   ├── Viamus.Azure.Devops.Mcp.Server.Tests/
│   │   ├── Configuration/
│   │   ├── Errors/
│   │   ├── Middleware/
│   │   ├── Models/
│   │   ├── Services/
│   │   ├── Tools/
│   │   └── Transport/          # Local HTTP/STDIO protocol integration tests
│   └── Viamus.Azure.Devops.Mcp.Stdio.Tests/
│       ├── StdioHostTests.cs
│       └── StdioProtocolTests.cs
├── docs/stdio-and-error-handling.md
├── .github/
├── .env.example
├── docker-compose.yml
├── install-mcp-azure-devops.ps1
├── CONTRIBUTING.md
├── CODE_OF_CONDUCT.md
├── SECURITY.md
└── LICENSE
```

## API Reference

### Work Item DTOs

#### WorkItemDto
Complete work item details including all standard fields and custom fields.

#### WorkItemSummaryDto
Lightweight representation with essential fields (Id, Title, Type, State, Priority) for list views.

#### WorkItemCommentWithImageDto
Returns the work item ID, comment format, linked attachment and created comment.

Use `add_work_item_comment_with_image` with `workItemId`, `comment`, `imageFileName` and `imageBase64`. Supply raw Base64 or an image data URL for a PNG, JPEG, GIF or ICO file up to 10 MiB. The optional `altText` defaults to the filename without its extension. The default `format` is `html`. Use `markdown` for Markdown comments.

The tool verifies the work item before uploading. Azure saves the upload, attachment link and comment separately. On `IMAGE_COMMENT_UNCONFIRMED`, check `get_work_item_attachments` and `get_work_item_comments` before retrying. Repeating the call can duplicate an attachment or comment.

#### WorkItemCommentDto
Represents a comment on a work item with author and timestamp.

### Git DTOs

#### RepositoryDto
Repository details including Id, Name, DefaultBranch, URLs, Size, and project information.

#### BranchDto
Branch information including Name, ObjectId (commit), and creator details.

#### GitItemDto
Represents a file or folder in a repository with Path, ObjectId, GitObjectType, and IsFolder flag.

#### GitFileContentDto
File content with Path, Content (text), IsBinary flag, Encoding, and Size.

### Pull Request DTOs

#### PullRequestDto
Complete pull request details including:
- PullRequestId, Title, Description
- SourceBranch, TargetBranch
- Status (Active, Abandoned, Completed)
- CreatedBy, CreationDate, ClosedDate
- Reviewers list, MergeStatus, IsDraft
- Repository and Project information

#### PullRequestReviewerDto
Reviewer information including DisplayName, Vote (-10 to 10), IsRequired, and HasDeclined status.

#### PullRequestThreadDto
Comment thread with Id, Status (Active, Fixed, etc.), FilePath, LineNumber, EndLineNumber, and Comments list.

#### PullRequestCommentDto
Individual comment with Id, Content, Author, timestamps, and CommentType.

### Pipeline/Build DTOs

#### PipelineDto
Pipeline (build definition) details including Id, Name, Folder, ConfigurationType, and QueueStatus.

#### BuildDto
Comprehensive build information including:
- Id, BuildNumber, Status, Result
- SourceBranch, SourceVersion
- RequestedBy, RequestedFor
- QueueTime, StartTime, FinishTime
- Definition details, LogsUrl, Reason, Priority

#### BuildLogDto
Build log metadata with Id, Type, Url, LineCount, and timestamps.

#### BuildTimelineRecordDto
Timeline record (stage, job, or task) with Id, ParentId, Type, Name, State, Result, timing information, and error/warning counts.

---

## Development

### Running Tests

```bash
# Run all tests
dotnet test

# Run specific test class
dotnet test --filter "FullyQualifiedName~WorkItemToolsTests"

# Run with coverage
dotnet test --collect:"XPlat Code Coverage"
```

### Building

```bash
# Debug build
dotnet build

# Release build
dotnet build -c Release
```

### Contributing

We welcome contributions! Please see [CONTRIBUTING.md](CONTRIBUTING.md) for:
- Development setup
- Coding standards
- How to add new MCP tools
- Pull request guidelines

---

## License

This project is licensed under the [MIT License](LICENSE).

---

## Links

- [Model Context Protocol](https://modelcontextprotocol.io/)
- [Azure DevOps REST API](https://learn.microsoft.com/en-us/rest/api/azure/devops/)
- [Report an Issue](https://github.com/viamus/mcp-azure-devops/issues)
