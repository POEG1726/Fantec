# Contract additions

- `FantecJsonContext` provides the source-generated JSON metadata shared by the pipe client and service and usable by AOT callers.
- `PipeRequest`, `PipeMessage`, `PipeError`, and `PipeArguments` define the v1 JSON line envelope, correlated replies, event notifications, and named arguments. The opening `hello` request identifies the connection's `ClientKind`. Operations and events keep their existing public DTOs and interface signatures.

