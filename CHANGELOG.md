# Changelog

All notable changes to this project are documented in this file.

## [Unreleased]

## [1.4.2] - 2026-12-25

### Added

- Team-scoped child content reads and revision-checked description previews and updates through `workflow_board_request`.
- Validation-only child creation and type-specific field metadata through `previewCreate` and `creationField`.
- Revision, team project, tags and explicit empty relation lists for work item reads when relations are requested.

## [1.4.1] - 2026-12-25

### Changed

- `workflow_board_request` now uses the team's board mappings and the item's field metadata. Supply `board` explicitly for `board`, `previewMove` and `move`.
- `postComment` accepts nonempty HTML with client-defined formatting. Images and markers are optional.

## [1.4.0] - 2026-12-25

### Added

- Work item activity and transition history for one or several items, including time spent in each state and column (#18).
- Work item relationships and hierarchy trees for tracing parents, children, dependencies and tests (#19).
- Explicit pull request auto-completion controls through `set_pull_request_auto_complete` (#21).
- Git references, commit history, file contents at a revision, changed-file comparisons, branch policy configuration and pull request policy evaluations (#22).
- `workflow_board_request` for board reads, revision-checked assignments and work item transitions, validation previews and formatted comments (#24).
- `add_work_item_comment_with_image` uploads an image, attaches it to a work item and embeds it in an HTML or Markdown comment (#25).
- `complete_pull_request_with_policy_override` requests completion of an active pull request with an explicit override reason and Azure DevOps permission enforcement (#23).
- A .NET 10 STDIO host in `src/Viamus.Azure.Devops.Mcp.Stdio`, sharing Azure DevOps tools and configuration with the HTTP host through `Viamus.Azure.Devops.Mcp.Core` (#20).
- Centralized MCP tool errors with `isError`, actionable messages, stable error codes, HTTP status when available, and a transient-failure indicator for PAT/authentication, permission, resource, rate-limit, network, timeout, configuration, and unexpected failures.
- Local HTTP and STDIO protocol integration tests, including a simulated Azure DevOps authentication failure over HTTP, safe handling of unsupported insecure Basic authentication, and continued tool discovery after failures.
- A STDIO configuration and error recovery guide, covering both transports, multiple organizations, PAT replacement, and protocol diagnostics.

### Fixed

- Azure DevOps SDK clients are created only when needed, so invalid or expired PATs no longer block MCP initialization and tool discovery.
- Wiki reads no longer interpret authentication failures as missing resources based on exception message text.
- Existing tool validation error responses now also set the MCP failure flag.
- STDIO runtime logs go to stderr and configuration loads relative to the executable.
- Documentation now includes all 60 tools, the shared Core layout, direct .NET configuration, current PAT scopes, and HTTP API key header options.

## [1.3.0] - 2026-07-20

### Added

- Multi-organization Azure DevOps configuration with organization-specific PATs, default projects, and an optional `organization` argument across MCP tools. The existing single-organization configuration remains supported.
- Wiki tools for listing wikis and reading wiki pages.
- Work item attachment upload, download, and metadata tools.
- Work item discussion retrieval and pull request thread comments.
- Pull request thread creation, status updates, and pull request updates.
- Work item relation linking.
- `ActivatedDate` and `ClosedDate` fields in work item responses.

### Fixed

- Work item parent IDs are now derived from the Azure DevOps `Hierarchy-Reverse` relation.

### Removed

- Flow analytics, WIP analysis, bottleneck, workload, and aging report tools introduced in v1.2.0.

### Upgrade notes

- Existing single-organization installations do not require configuration changes.
- To use more than one organization, configure `AzureDevOps:DefaultOrganization` and `AzureDevOps:Organizations`, or the equivalent environment variables documented in `.env.example`.
- Clients that used the removed analytics tools must migrate those workflows before upgrading.

[Unreleased]: https://github.com/viamus/mcp-azure-devops/compare/v1.4.2...HEAD
[1.4.2]: https://github.com/viamus/mcp-azure-devops/compare/v1.4.1...v1.4.2
[1.4.1]: https://github.com/viamus/mcp-azure-devops/compare/v1.4.0...v1.4.1
[1.4.0]: https://github.com/viamus/mcp-azure-devops/compare/v1.3.0...v1.4.0
[1.3.0]: https://github.com/viamus/mcp-azure-devops/compare/v1.2.0...v1.3.0
