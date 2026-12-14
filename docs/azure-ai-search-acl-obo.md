# Native Azure AI Search document ACLs with APIM and OBO

Research checked 2026-12-10. The existing Kamervragen path still uses shared Search access.
An isolated `asrdocs` implementation is in progress; cloud resources have not yet been
provisioned. Native Search permission filtering adds per-user document authorization without
changing the Copilot Studio topic contract.

See the [Copilot Studio AI Search knowledge guide](copilot-studio-ai-search-knowledge.md)
for the current connector setup and end-user OBO flow.

## Request flow

```text
Copilot Studio signed-in user
  -> Azure API Connections gets a connector token and exchanges it for the knowledge API
  -> APIM validates the knowledge API audience, connector client and access_as_user scope
  -> APIM's OBO policy exchanges the assertion for a delegated Azure AI Search token
  -> APIM calls Search with two distinct credentials:
       Authorization: Bearer <APIM managed-identity token>
       x-ms-query-source-authorization: <delegated user Search token>
  -> Search authorizes APIM's Search role and filters documents by the user's permissions
  -> only authorized results and citations return to the topic
```

If a separate trusted backend performs the OBO exchange, it should perform the Search call
itself rather than return the delegated bearer token to APIM or Copilot Studio. In that
variant, the backend's identity (rather than APIM's) needs the Search data-plane role.

The two Search headers represent different identities and are both required:

- `Authorization` authenticates the Search data-plane caller. In the existing design, keep
  APIM's system-assigned managed identity and its **Search Index Data Reader** role.
- `x-ms-query-source-authorization` identifies the delegated user whose document permissions
  Search evaluates. For ACL-protected queries, this must be a user token for Azure AI Search,
  not the incoming token whose audience is the knowledge API.

The Search request can otherwise keep its existing text, semantic and vector query shape.
Search applies its native permission filter internally; do not build a client-controlled
ACL filter or accept user/group IDs as query parameters.

## Index permission fields

Enable `permissionFilterOption` and add top-level, filterable permission fields. For example:

```json
{
  "permissionFilterOption": "enabled",
  "fields": [
    {
      "name": "allowedUserIds",
      "type": "Collection(Edm.String)",
      "filterable": true,
      "retrievable": false,
      "permissionFilter": "userIds"
    },
    {
      "name": "allowedGroupIds",
      "type": "Collection(Edm.String)",
      "filterable": true,
      "retrievable": false,
      "permissionFilter": "groupIds"
    }
  ]
}
```

For custom ingestion, populate these fields with Microsoft Entra **object IDs** (GUIDs), not
UPNs or email addresses. A matching user grant **or** group grant is sufficient. When content
is chunked, every searchable chunk must carry the correct permissions; permission changes
must be propagated to all affected chunks. Keep permission fields non-retrievable in
production, and ensure the ingestion pipeline derives grants from a trusted source rather
than ordinary document content.

The current Microsoft guidance documents Entra user/group object IDs and the special value
`none` (or an empty list) for no grant; it does not document a wildcard `"all"` user ID.
Represent tenant-wide access with a dynamic Entra security group for enabled tenant users,
and place its object ID in `groupIds`. Search still requires a delegated user token in
`x-ms-query-source-authorization` to evaluate that user's group memberships.

## OBO and APIM implications

The existing connector OBO exchange ends with a token for the knowledge API. Search's
`x-ms-query-source-authorization` requires a delegated token for the Search resource
(`https://search.azure.com/.default` in the current Microsoft guidance). The knowledge API
path must therefore perform a second, server-side OBO exchange using the incoming user
assertion and a confidential-client credential, with the appropriate delegated permission
and consent. This can be an APIM OBO policy or a trusted backend that performs the exchange
and Search call itself. Do not return the exchanged bearer token to Copilot Studio or another
untrusted caller. The API registration created for this repo currently defines the inbound
`access_as_user` scope and does not create the credential or downstream permission needed
for this second exchange.

The existing APIM `authentication-managed-identity` policy only obtains the identity used to
call the Search backend; it does not exchange the incoming user's token on their behalf.
The isolated ASR Docs policy therefore performs a second OBO exchange using a confidential
knowledge API registration federated to APIM's managed identity. It sends the resulting
delegated Search token only in `x-ms-query-source-authorization`; the backend's
`Authorization` continues to use APIM's Search-authorized managed identity. No client
secret is required. The dedicated API validates its tenant, audience, connector client and
delegated scope; an OBO error returns a denial and never retries unfiltered.

The Search API version used by the current policy is `2024-07-01`. The native ACL query
documentation reviewed for this design identifies REST API `2026-10-01` as the GA version
for permission-filtered queries. Update the policy version and validate the index schema and
query against that version as part of the proof of concept.

## Repository changes if this design is adopted

1. Add trusted ACL ingestion and refresh for every document/chunk in the index.
2. Extend the knowledge API's Entra registration and secure credential handling to support
   the delegated OBO exchange for Search; obtain the required delegated consent.
3. Implement a secure OBO exchange from the validated incoming knowledge API token to a
   Search-scoped user token.
4. Update the APIM/Search caller so every Search operation (including `GetItems` and
   `SearchDocuments`) sends the user token in `x-ms-query-source-authorization` while
   retaining managed identity in `Authorization`.
5. Upgrade to the documented Search API version and test allowed and denied users, groups,
   missing/invalid tokens, permission revocation, and chunk-level ACL propagation.

Continue using end-user connector credentials, connector sharing and the consent-card
bypass described in the [knowledge guide](copilot-studio-ai-search-knowledge.md). Maker
credentials would cause Search to evaluate the maker's permissions, not the requesting
user's. Strip or overwrite any caller-supplied `x-ms-query-source-authorization` and
elevated-read headers. If the user token is missing, invalid or cannot be exchanged, fail
the request; never retry unfiltered or with elevated read. Secure citation URLs independently
because an ACL-filtered Search response does not secure the linked document itself.

For sources without a suitable native permission model, application-managed security
trimming is an alternative, but then the application must authenticate the user, resolve
trusted grants and enforce a security filter on every query. A filterable field or
`retrievable: false` alone is not authorization.

## References

- [Query-time ACL and RBAC enforcement in Azure AI Search](https://learn.microsoft.com/azure/search/search-query-access-control-rbac-enforcement)
- [Index document ACLs with the push REST APIs](https://learn.microsoft.com/azure/search/search-index-access-control-lists-and-rbac-push-api)
- [Document-level access control overview](https://learn.microsoft.com/azure/search/search-document-level-access-overview)
- [Security filters for trimming Azure AI Search results](https://learn.microsoft.com/azure/search/search-security-trimming-for-azure-search)
- [Microsoft identity platform OBO flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow)
