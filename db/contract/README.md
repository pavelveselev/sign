# External contract: source system ↔ signing router service

This document specifies the database objects the signing router service (`Invest.Sign.Router`)
uses in the external Oracle schema. The service only **reads** from Oracle: it uses the views
listed here and writes nothing.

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

## Grants

```sql
GRANT SELECT ON <external_schema>.sign_incoming_document_v TO <service_account>;
-- and the same for every other incoming document view
```
