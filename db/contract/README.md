# External contract: source system ↔ signing router service

This document specifies the database objects the signing router service (`Invest.Sign.Router`)
uses in the external Oracle schema. The service reads the incoming document views and calls the
write-back procedures listed here; it has no tables of its own in Oracle and writes nothing else.

- The external schema name is a service configuration parameter (`Oracle:ExternalSchema`). The service
  always qualifies object names with it, so no synonyms are needed.
- Oracle 19c or newer.
- A reference implementation for development and tests is in [`db/stub/`](../stub).

## Incoming document views

Documents to be routed for signing come from one or more views. Each route (document type) names
its view in code (`SigningRoute.SourceView`); several document types may share a view. The service
reads from a view only the rows whose `doc_type` has a route on that view; rows of other types are
ignored.

| Object | Kind | Service needs |
|---|---|---|
| `sign_incoming_document_v` | view | `SELECT` |
| other views named by routes | view | `SELECT` |
| `sign_document_set_signed` | procedure | `EXECUTE` |
| one write-back procedure per view, named by routes | procedure | `EXECUTE` |

### Base columns

Every incoming document view has these columns (names are case-insensitive, unquoted):

| Column | Type | Null | Meaning |
|---|---|---|---|
| `doc_id` | `VARCHAR2` or `NUMBER` | no | Document id, unique within its `doc_type` |
| `doc_type` | `VARCHAR2(100 CHAR)` | no | Document type; selects the route |
| `file_name` | `VARCHAR2(1000 CHAR)` | yes | File name, or the full path to the file (e.g. `\\share\path\doc.pdf`) |
| `content_hash` | `VARCHAR2(200 CHAR)` | yes | Hash of the source document |
| `created_at` | `TIMESTAMP WITH TIME ZONE` | no | When the document appeared |

### Additional columns

Any other column of a view is an attribute of the document. The service stores the attributes as a
JSON object, key = column name in lower case; route conditions and stages read them by that name.
NULL becomes JSON `null` (the attribute is treated as absent).

| Column type | JSON value |
|---|---|
| `VARCHAR2`, `NVARCHAR2`, `CHAR`, `NCHAR`, `CLOB`, `NCLOB` | string |
| `NUMBER`, `FLOAT` | number (more than 28 significant digits are rounded) |
| `BINARY_FLOAT`, `BINARY_DOUBLE` | number (`NaN`, `Inf` as a string) |
| `DATE` | string `yyyy-MM-ddTHH:mm:ss`, no time zone |
| `TIMESTAMP` | string `yyyy-MM-ddTHH:mm:ss[.fffffff]`, no time zone |
| `TIMESTAMP WITH [LOCAL] TIME ZONE` | string in UTC, `yyyy-MM-ddTHH:mm:ss[.fffffff]Z` |

Any other column type (`BLOB`, `RAW`, `LONG`, `XMLTYPE`, intervals, …) is not supported: the view
is reported as not matching the contract and is not read until fixed. The service reads the column
list of a view once (from `ALL_TAB_COLUMNS`) and expects it not to change while the service runs.

### Guarantees

- `(doc_type, doc_id)` is unique across **all** views: the same pair must not appear in two views.
- Rows never disappear and never change once visible.
- A row becomes visible only after the document is complete (committed).

Each view is read page by page ordered by `(created_at, doc_type, doc_id)`, starting from the latest
`created_at` the service already knows **from that view** minus a lookback window
(`Router:DiscoveryLookback`), and documents it already has are skipped. Filtering by `created_at`
should therefore be efficient (index on the underlying table). A view the service has never read
before is read from the beginning.

## Write-back procedures

Every incoming document view has one procedure that receives the result of signing: it sets the status of
the document in the source system and stores the signature. The service calls it at the final stage of a
route (`OracleWriteBackStage`), once the signature has been obtained and stored on the service side. The
procedure name is set by the route; all procedures have the same parameters:

```sql
PROCEDURE <name>(
    p_doc_id           IN VARCHAR2,  -- doc_id from the view (a NUMBER id comes as its decimal string)
    p_doc_type         IN VARCHAR2,  -- doc_type from the view
    p_status           IN VARCHAR2,  -- status to set; SIGNED
    p_signature        IN BLOB,      -- signature file content
    p_signature_name   IN VARCHAR2,  -- signature file name, e.g. doc.pdf.sig
    p_signature_sha256 IN VARCHAR2,  -- SHA-256 of the signature, lower-case hex
    p_request_id       IN VARCHAR2   -- id of the service request, unique per stage
);
```

The service passes arguments by name (`p_doc_id => ...`), so the order of the parameters does not matter.

Requirements:

- **Idempotent.** The call may be repeated with the same arguments (the service retries a step after a
  failure, also when the call has already been committed). A repeated call for the same
  `(p_doc_type, p_doc_id)` must succeed and must not duplicate the signature.
- **No `COMMIT` or `ROLLBACK` inside.** The service calls the procedure in its own transaction and commits it.
- An exception means a technical error: the service retries the call with a growing delay and, after
  `Engine:MaxAttempts` failures in a row, finishes the route with `ATTEMPTS_EXHAUSTED`.

## Grants

```sql
GRANT SELECT  ON <external_schema>.sign_incoming_document_v TO <service_account>;
GRANT EXECUTE ON <external_schema>.sign_document_set_signed TO <service_account>;
-- and the same for every other incoming document view and its write-back procedure
```
