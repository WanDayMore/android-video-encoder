# Antigravity Workspace Rules — AndroidVidStream

## 1. Mandatory Pre-Task Context
Before proposing plans or editing code, read the relevant files in `/docs`:
* **Always read:** `docs/PRD_SYSTEM.md`, `docs/PROTOCOL.md`, `docs/TECH_STACK.md`.
* **When editing `/android-app`:** Also read `docs/PRD_ANDROID.md` and `docs/DESIGN_ANDROID.md`.
* **When editing `/desktop-app`:** Also read `docs/PRD_DESKTOP.md` and `docs/DESIGN_DESKTOP.md`.

## 2. Cross-App Isolation & Contract Guardrails
1. **Strict Directory Scoping:**
   * In an Android-focused session, NEVER modify files inside `/desktop-app`.
   * In a Desktop-focused session, NEVER modify files inside `/android-app`.
2. **Protocol Lock (`docs/PROTOCOL.md`):**
   * `docs/PROTOCOL.md` is the single source of truth for ports, mDNS service names, TLS/PIN pairing, binary frame headers, and JSON control commands.
   * If a task requires altering any wire field, port, or state transition, **STOP** and ask to update `docs/PROTOCOL.md` first before touching source code.

## 3. Execution & Token Discipline
* **Plan Before Multi-File Edits:** Output a concise, numbered file-by-file plan (max 6 bullets) and wait for confirmation before creating or modifying more than 2 files.
* **No New Packages Without Permission:** Never run `dotnet add package` or modify `libs.versions.toml` / `build.gradle.kts` with new dependencies without asking first.
* **Verify Before Finishing:**
  * For `/android-app`, run `./gradlew assembleDebug` to confirm zero compilation errors.
  * For `/desktop-app`, run `dotnet build` to confirm zero compilation errors.
* **Living Documentation:** At the end of every completed milestone, update `docs/PROGRESS.md` (`[x]` completed items) and log any architectural changes in `docs/ARCHITECTURE.md`.