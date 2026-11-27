# Author a custom server template

A server template describes how TogetherServer launches an owner-installed Windows dedicated server. It defines launch arguments, game ports, an optional status query, a log source, and a fixed graceful Stop command. The Host reviews the definition and chooses the executable, working folder, and save folder before creating a profile. Existing Custom PowerShell profiles use **Advanced PowerShell scripts**.

Start with the [synthetic example](../../templates/example-console.server-template.json) and use the [v1 JSON schema](../../contracts/server-template.v1.schema.json) in your editor. The example demonstrates the format with invented software and ports.

## Define the template

Save a UTF-8 `.server-template.json` file up to 32 KiB. Field names and option values are case-sensitive. The validator rejects unknown fields and duplicate keys. Keep the same `id` across revisions and update `revision` when any behavior changes.

| Field | What to enter |
| --- | --- |
| `schemaVersion` | `1` for this format. |
| `id`, `revision`, `name` | A stable ID of up to 64 lowercase characters, a revision of up to 40 characters, and a display name of up to 80 characters. Start and end the ID with a lowercase ASCII letter or digit. Use lowercase ASCII letters, digits, `.`, `_`, and `-` in between. |
| `arguments` | Up to 32 strings of at most 512 characters, one per argument passed to the executable. Spaces within a string stay in that argument. |
| `defaultGamePort`, `primaryProtocol` | The suggested game port and its `TCP` or `UDP` protocol. The Host sets the actual game port when configuring the profile. |
| `additionalPorts` | Up to eight extra game ports with `protocol`, `port`, and `label`. An optional `family` is `Any`, `IPv4`, or `IPv6` and defaults to `Any`. Declare only ports the server uses. |
| `statusProtocol` | `None`, `TcpListener`, `A2S`, `MinecraftJava`, or `MinecraftBedrock`. The query uses the primary game port on loopback. `TcpListener` and `MinecraftJava` require TCP. `A2S` and `MinecraftBedrock` require UDP. |
| `logSource`, `logFile` | Choose `Console` to capture process output, `File` to read a log inside the working folder, or `None`. `File` requires a relative path of up to 240 characters such as `logs/server.log`. |
| `commandTransport`, `stopCommand` | Choose `Stdin`, `WindowsConsole`, or `Rcon` if the server accepts console commands. Set `stopCommand` to one documented graceful Stop command of up to 128 characters. Omit the field or set it to `null` for manual shutdown. Choose `None` when the server has no supported command transport. |
| `defaultManagementPort` | An optional suggested port for `Rcon`. The actual Host management port must differ from all declared game port numbers. Keep management access local. |
| `sourceUrl`, `testedVersion` | Optional upstream HTTPS reference and the version actually tested. Use a public docs URL without credentials, a query, or a fragment. |

Ports are in the range 1024–65535. Declare the full set of game ports, including any required discovery ports. When the game reads its port from its own settings, configure the Host profile to match. A local TCP listener confirms a connection to a listening socket. A game status reply confirms what that local server reported. Only a real client session can verify a join through the intended route.

### Pass launch arguments

Put each argument in a separate JSON string. For example, `["--port", "{gamePort}", "--label", "Shared Adventure"]` produces four arguments. The executable receives values directly without a shell. Use the placeholders below when settings vary by Host profile.

| Placeholder | Value at launch |
| --- | --- |
| `{gamePort}` | The profile's game port. |
| `{managementPort}` | The local management port for a template that uses `Rcon`. |
| `{saveDirectory}` | The full save folder selected by the Host. |
| `{workingDirectory}` | The full working folder selected by the Host. |
| `{worldId}` | The profile's world name as a single file-name segment. |

Put a directory placeholder at the start of the argument value. You can add a relative child with forward slashes, such as `--config={workingDirectory}/server.ini` or `{saveDirectory}/{worldId}.save`. Review game-specific relative paths and confirm where the executable writes its world. The parser rejects shell syntax and common credential switches. Review all literal arguments for private values before sharing.

The portable file carries the definition and the suggested defaults. Keep passwords, pairing codes, account names, world names, local addresses, executable paths, and real save contents out of it. Configure any RCON password separately on the Host and in the game server. The template can refer to the management port with `{managementPort}`. The supported RCON adapter uses Source-style framing with a single response packet. It verifies the managed process owns the IPv4 loopback listener and the accepted connection before sending credentials.

Select the dedicated server executable that stays alive for the whole run. If the recorded executable exits without a confirmed Stop, TogetherServer holds the world reservation until you review the processes and archive that run. Standard input sends UTF-8 lines. Console and file capture decode UTF-8. File capture starts with new data for the run and follows log rotation within the selected working folder.

## Validate and contribute

1. Run code-only verification from the repository root to exercise the shared parser and the checked-in example. `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify-code-only.ps1`
2. Validate your file with a built TogetherServer candidate on a separate approved test PC or unattended Windows session. The validator reads the definition and returns its validation result.

   ```powershell
   $validation = Start-Process -FilePath '.\local-data\release\TogetherServer.exe' `
       -ArgumentList '--validate-server-template', 'templates\example-console.server-template.json' `
       -NoNewWindow -Wait -PassThru
   $validation.ExitCode
   ```

3. In Host, choose **New server**, then **Custom game** and **Server executable**. Select **Import template** to load the definition. Bind the intended executable and check the **Server launch preview** in Review. To save a portable definition, choose **Share a template** and **Export template**.
4. Use a disposable copy of a world to verify launch, the selected log source and status protocol, the configured Stop, process exit, and a recognizable save change that survives restart. Record the actual game version and which checks passed, failed, or remain open. Process, browser, and real-game checks require the approved separate machine or session described in the [testing guide](testing.md).
5. Submit the template under `templates/` with a public upstream reference and a short evidence summary. Omit any absolute path, credential, private log, or personal detail from the template and evidence. Include separate Friend-PC and real client join results only if you observed them on the intended route.

An assigned Friend with Start permission can use the saved profile through the existing fixed lifecycle request when the Host enables remote controls. The executable template's counts are display evidence and cannot authorize Friend Stop or automatic shutdown. A valid schema and successful fixture check provide source evidence. Real join and save/restart results apply to the exact setup tested. Official support follows the [built-in driver acceptance requirements](../07-ADDING-A-GAME.md#required-evidence).
