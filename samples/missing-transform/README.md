# Copilot exercise: author a missing transform

This exercise starts with a native control-flow definition that calls a deliberately **unimplemented** module, `sample-partner-code-normalize`. Use Mulse to prepare a prompt, then use GitHub Copilot in Visual Studio to write the C# plugin. Nothing is installed or sent to an AI service automatically. Use only synthetic data and a development workspace.

The definition is an **augment definition**, not a complete importable top-level flow. It passes the fixed literal `  ac-42  ` to the missing transform and writes the result to the named input's `normalizedPartnerCode` metadata. It does not read a partner code from an actual message or deliver anything by itself. A durable flow requires a single payload with `group` and a stable unique `messageId` metadata value; the isolated tester supplies sample values by default.

## 1. Open the example and prepare the prompt

1. Start Mulse and sign in. Open the installed **Demo: Author a missing transform with Copilot** starter from **Flows**, or create a new, unsaved flow and add **Control flow** from the toolbox. Open its **Edit steps** / **Augment steps** workspace.
2. Expand **Advanced native definition JSON**. Replace the contents with [`native-flow.json`](native-flow.json), then move focus out of the text box to apply it. This replaces the current augment definition; use the demo starter or a new flow, not an unrelated flow.
3. An incomplete/incompatible node warning is expected because the transform is not installed. Keep the starter disabled and do not save the modified flow yet: Mulse rejects missing module references even in disabled flows. Expand **Explain this flow**, select **Explain the flow**, then choose **Prepare a prompt** next to `sample-partner-code-normalize`.
4. Paste the specification below into **What should this module do?**, select **Build the prompt**, and copy the resulting prompt into GitHub Copilot Chat in Visual Studio. The prompt is built locally and contains setting names, not values; the description you type is included. Review everything before sharing it.

```text
Implement a deterministic, side-effect-free partner-code normalizer. Accept exactly one JSON string and no settings. Trim ASCII spaces from both ends, then remove all remaining ASCII spaces and hyphens. The remaining characters must be ASCII letters or digits, with at least one character; reject all other characters. Return the result as an uppercase invariant JSON string. Reject missing, null, non-string, empty and invalid inputs with a clear exception naming the module. Honor cancellation. Examples: "  ac-42  " -> "AC42"; "a b-09" -> "AB09"; " -- " and "A/B" must fail. Include xUnit tests for these cases, cancellation, wrong argument count and non-string/null inputs. Use TestContext.Current.CancellationToken for asynchronous calls that accept a cancellation token; link it when a test needs its own cancellation source.
```

Ask Copilot to use the module ID and `ITransformModule` contract from the prompt and the SDK version in this repository. Review the generated code and tests; AI output is not proof of correctness. A transform used by a durable flow can be replayed, so it must have no network calls, filesystem writes, mutable global state, or other side effects. Plugin code runs with the Service process's permissions.

## 2. Try the flow with a mock

Before implementing anything, expand **Test native control flow with mocks**. Enter `{}` as synthetic input text. Under **Transform: sample-partner-code-normalize**, check **Supply explicit mock**, enter `AC42` as **Output text**, and select **Run isolated test**. The transform call should show the JSON string `"  ac-42  "`; the output metadata should contain `normalizedPartnerCode: AC42`.

This test invokes the supplied mock, **not** the plugin or Copilot-generated code. It shows that the surrounding definition uses the result, not that the normalization logic works. Without the explicit mock, the isolated test fails rather than calling a real module.

## 3. Build, test, and load the implementation

1. Create a separate class library in the repository (the commands below run from the repository root):

   ```powershell
   dotnet new classlib -n PartnerCodePlugin -o .\samples\PartnerCodePlugin -f net8.0
   dotnet add .\samples\PartnerCodePlugin\PartnerCodePlugin.csproj reference .\Mulse.Modules\Mulse.Modules.csproj
   ```

2. Add the reviewed Copilot-generated transform and an `IModuleInstaller` that calls `builder.AddTransform<...>()`. Keep the exact module ID. In the new project file, set `CopyLocalLockFileAssemblies` to `true` and `OutDir` to `..\..\Service\plugins\PartnerCodePlugin\$(TargetFramework)\`. Remove the generated `Class1.cs` if it is unused. The [module developer guide](../../Module-Developer-Guide.md#a-minimal-raw-module-package) and `Mulse.SamplePlugin\RegexReplaceTransformModule.cs` show the SDK conventions; the project must use the SDK from the same Mulse release as the host.
3. Add and run the generated xUnit tests in a test project referencing the plugin. Verify the specification examples, invalid arguments and cancellation against the **actual transform**; do not rely on the isolated mock test. Inspect the code, installer and test results before loading the package.
4. Build the plugin:

   ```powershell
   dotnet build .\samples\PartnerCodePlugin\PartnerCodePlugin.csproj -c Release -f net8.0
   ```

   Deploy the complete output folder, including its dependency manifest and private dependencies, to the Service's configured plugin directory. The `OutDir` above targets the repository's usual local Service plugin directory; a container or customized Service may use a different directory.
5. In **Modules > Module Packages**, wait for discovery, then load the trusted package. Return to the Designer and choose **Refresh modules**. Reopen **Explain this flow** and select **Explain the flow**: the missing-module entry should be gone. The isolated tester still uses mocks even after loading.

To use the definition in a real flow, separately configure and test a source, parser, route and safe destination, supply the required durable metadata, and replace the fixed literal with a suitable message expression. Save and enable only after validation and review. For package discovery, dependencies, and deployment details, see the [module developer guide](../../Module-Developer-Guide.md#lifecycle-and-hot-loading).
