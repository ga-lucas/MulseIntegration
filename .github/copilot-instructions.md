# Test authoring

- In xUnit tests, pass `TestContext.Current.CancellationToken` to methods that accept a cancellation token, including nested calls and concurrent operations. Use a linked token when the test also requires its own cancellation source. When testing cancellation behavior itself, use the test-specific token as needed and link it to the test context where appropriate. Avoid introducing xUnit1051 warnings or suppressing them instead of passing the appropriate token.
