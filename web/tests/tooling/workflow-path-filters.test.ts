// @vitest-environment node
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { posix, resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { parse } from "yaml";

// ci.yml runs a test only when a path filter matches the change, so a file that a test reads and no filter matches
// merges green and leaves main broken. A compose-only Mongo tag bump did exactly that: the Architecture and Unit tests
// parse the files under deploy/, and every Testcontainers fixture (Contract and Integration) takes its Mongo image from
// deploy/docker-compose.yml. A path filter on a push only sees that push, so a cancelled main run hides its files too.

const repoRoot = resolve(__dirname, "../../..");
const BACKEND_CONDITION = "needs.changes.outputs.backend == 'true'";
const IMAGES_CONDITION = "needs.changes.outputs.images == 'true'";
const WEB_CONDITION = "needs.changes.outputs.web == 'true'";

// Files outside src/, tests/, contracts/, scripts/ and deploy/ (checked as a whole below) that a .NET test reads by
// name, with one test class that reads each. A new read of such a file needs a row here.
const DOTNET_READS = [
  { file: ".github/workflows/ci.yml", reader: "RoleRadar.Tests.Integration/TestLaneCoverageTests" },
  { file: ".pre-commit-config.yaml", reader: "RoleRadar.Tests.Architecture/LayeringAndAppendOnlyArchitectureTests" },
  { file: "RoleRadar.sln", reader: "RoleRadar.Tests.Architecture/LayerDependencyArchitectureTests" },
  { file: "global.json", reader: "RoleRadar.Tests.Architecture/AppHostComposeParityArchitectureTests" },
  { file: "Directory.Packages.props", reader: "RoleRadar.Tests.Architecture/AppHostComposeParityArchitectureTests" },
  { file: "README.md", reader: "RoleRadar.Tests.Unit/Infrastructure/MongoOptionsReadmeConsistencyTests" },
  { file: "docs/api/odata-queries.md", reader: "RoleRadar.Tests.Integration/ODataDocsExamplesTests" },
  { file: "docs/api/problems.md", reader: "RoleRadar.Tests.Unit/Api/ProblemDocumentMappingTests" },
  { file: "docs/demo.md", reader: "RoleRadar.Tests.Unit/Demo/DemoAbsentFromDefaultsTests" },
  { file: "docs/images/manifest.json", reader: "RoleRadar.Tests.Unit/Demo/DemoDatasetTests" },
  ...[
    "docs/adr/0049-local-observability-apphost-and-dashboard.md",
    "docs/adr/0053-aspire-13-6-5-security-fix-release-age-waiver.md",
    "specs/015-observability/contracts/local-dev-loop.md",
    "specs/015-observability/plan.md",
    "specs/015-observability/quickstart.md",
    "specs/015-observability/research.md",
    "specs/015-observability/tasks.md",
  ].map((file) => ({ file, reader: "RoleRadar.Tests.Architecture/AppHostComposeParityArchitectureTests" })),
  ...["specs/001-memory-replacement/contracts/mcp-tools.md", "specs/002-job-search-tracking/contracts/mcp-tools.md"].map(
    (file) => ({ file, reader: "RoleRadar.Tests.Integration/Tracking/ShippedHostTrackingIntegrationTests" }),
  ),
  { file: ".dockerignore", reader: "RoleRadar.Tests.Unit/Containers/DockerIgnoreCoverageTests" },
  { file: "Dockerfile", reader: "RoleRadar.Tests.Unit/Demo/DemoAbsentFromDefaultsTests" },
  { file: "web/server.ts", reader: "RoleRadar.Tests.Unit/Demo/DemoEnvironmentParityTests" },
  { file: "web/app/lib/oidc.server.ts", reader: "RoleRadar.Tests.Unit/Demo/DemoEnvironmentParityTests" },
  { file: "web/app/lib/session.server.ts", reader: "RoleRadar.Tests.Unit/Demo/DemoEnvironmentParityTests" },
  { file: "web/app/root.tsx", reader: "RoleRadar.Tests.Unit/Observability/NoCustomCorrelationTests" },
  { file: ".github/dependabot.yml", reader: "RoleRadar.Tests.Unit/Scripts/ScriptPortabilityTests" },
  { file: ".markdownlint-cli2.yaml", reader: "RoleRadar.Tests.Architecture/LayeringAndAppendOnlyArchitectureTests" },
];
// Gitignored local folders; nothing in them is committed, so no pull request can change them.
const LOCAL_ONLY_FOLDERS = new Set(["certs", "data"]);

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function record(value: unknown, what: string): Record<string, unknown> {
  if (!isRecord(value)) throw new Error(`ci.yml: ${what} is not a mapping`);
  return value;
}

function steps(job: Record<string, unknown>): Record<string, unknown>[] {
  const list: unknown = job["steps"];
  return Array.isArray(list) ? list.filter(isRecord) : [];
}

const workflow = record(parse(readFileSync(resolve(repoRoot, ".github/workflows/ci.yml"), "utf8")), "the document");
const jobs = record(workflow["jobs"], "jobs");
const changes = record(jobs["changes"], "jobs.changes");

/** The patterns of one dorny/paths-filter set; the action takes them as a YAML document inside a string. */
function filterPatterns(name: string): string[] {
  const step = steps(changes).find((s) => s["id"] === "filter");
  const filters = record(step?.["with"], "the filter step's inputs")["filters"];
  if (typeof filters !== "string") throw new Error("ci.yml: the filter step has no filters string");
  const patterns: unknown = record(parse(filters), "filters")[name];
  if (!Array.isArray(patterns)) throw new Error(`ci.yml: there is no '${name}' filter`);
  return patterns.filter((p): p is string => typeof p === "string");
}

function deployFiles(folder = "deploy"): string[] {
  return readdirSync(resolve(repoRoot, folder), { withFileTypes: true })
    .filter((entry) => !entry.name.startsWith(".") && !LOCAL_ONLY_FOLDERS.has(entry.name))
    .flatMap((entry) => {
      const relative = posix.join(folder, entry.name);
      return entry.isDirectory() ? deployFiles(relative) : [relative];
    });
}

function unmatched(files: string[], patterns: string[]): string[] {
  return files.filter((file) => !patterns.some((pattern) => posix.matchesGlob(file, pattern)));
}

/** The ubuntu step that runs a few Unit test classes by name on changes that skip the full suite. */
function namedUnitStep(): Record<string, unknown> | undefined {
  return steps(record(jobs["ubuntu-build-and-test"], "jobs.ubuntu-build-and-test")).find((s) =>
    String(s["run"]).includes('dotnet test tests/RoleRadar.Tests.Unit -c Release --no-build --filter "FullyQualifiedName~'),
  );
}

/** True when a change to `file` alone runs `reader`: through the full suite, or by name in the Unit step. */
function runsReader(file: string, reader: string): boolean {
  if (unmatched([file], filterPatterns("backend")).length === 0) return true;
  const named = [...String(namedUnitStep()?.["run"]).matchAll(/FullyQualifiedName~(\w+)/g)].map((match) => match[1]);
  return (
    reader.startsWith("RoleRadar.Tests.Unit/") &&
    named.some((name) => reader.endsWith(`/${name}`)) &&
    unmatched([file], filterPatterns("images")).length === 0
  );
}

/**
 * The workflow's concurrency group for one run. Understands only `${{ a.b }}` and `${{ a.b || c.d }}`, and throws on
 * anything else so that a new expression form is looked at rather than guessed.
 */
function concurrencyGroup(context: Record<string, string>): string {
  const group = record(workflow["concurrency"], "concurrency")["group"];
  if (typeof group !== "string") throw new Error("ci.yml: concurrency.group is not a string");
  return group.replace(/\$\{\{(.*?)\}\}/g, (_match, expression: string) => {
    const operands = expression.split("||").map((operand) => operand.trim());
    if (!operands.every((operand) => /^github(\.\w+)+$/.test(operand))) {
      throw new Error(`ci.yml: unsupported concurrency expression '${expression.trim()}'`);
    }
    return operands.map((operand) => context[operand]).find((value) => value) ?? "";
  });
}

function runContext(runId: string, extra: Record<string, string> = {}): Record<string, string> {
  return { "github.workflow": "CI", "github.ref": "refs/heads/main", "github.run_id": runId, ...extra };
}

// GitHub cancels the running run of a group when cancel-in-progress is true, and otherwise still replaces a pending run
// with a newer one. Only a group of its own keeps a main push from being dropped.
describe("ci.yml never drops a run that is not a pull request", () => {
  it("gives two pushes to main different concurrency groups", () => {
    expect(concurrencyGroup(runContext("101"))).not.toBe(concurrencyGroup(runContext("102")));
  });

  it("still cancels the superseded run of the same pull request", () => {
    const pullRequest = { "github.event.pull_request.number": "7", "github.ref": "refs/pull/7/merge" };
    expect(concurrencyGroup(runContext("101", pullRequest))).toBe(concurrencyGroup(runContext("102", pullRequest)));
    expect(record(workflow["concurrency"], "concurrency")["cancel-in-progress"]).toBe(true);
  });
});

describe("ci.yml runs the .NET tests that read a file when only that file changes", () => {
  it.each(DOTNET_READS)("$file runs $reader", ({ file, reader }) => {
    expect(existsSync(resolve(repoRoot, file)), `${file} is gone; update DOTNET_READS`).toBe(true);
    expect(runsReader(file, reader)).toBe(true);
  });

  // The Linux web gate (scripts/linux-web-check.sh) does not copy tests/ into its container.
  it.skipIf(!existsSync(resolve(repoRoot, "tests")))("names only test classes that exist", () => {
    const gone = DOTNET_READS.filter(({ reader }) => !existsSync(resolve(repoRoot, "tests", `${reader}.cs`)));
    expect(gone).toEqual([]);
  });

  it("does not count a test class that no filter and no named step would run", () => {
    expect(runsReader("LICENSE", "RoleRadar.Tests.Unit/Demo/DemoAbsentFromDefaultsTests")).toBe(false);
  });

  it("runs the named Unit step for backend and image changes", () => {
    expect(namedUnitStep()?.["if"]).toContain(BACKEND_CONDITION);
    expect(namedUnitStep()?.["if"]).toContain(IMAGES_CONDITION);
    expect(record(jobs["ubuntu-build-and-test"], "jobs.ubuntu-build-and-test")["if"]).toContain(IMAGES_CONDITION);
  });
});

// web/tests/tooling/compose-logging.test.ts parses the compose files; Vitest runs only in the web job.
describe("ci.yml runs the web tests when a deploy file changes", () => {
  it("matches every file under deploy/ with the web filter", () => {
    expect(unmatched(deployFiles(), filterPatterns("web"))).toEqual([]);
  });

  it("gates the web job on that filter", () => {
    expect(record(changes["outputs"], "jobs.changes.outputs")["web"]).toBe("${{ steps.filter.outputs.web }}");
    expect(record(jobs["web"], "jobs.web")["if"]).toContain(WEB_CONDITION);
  });
});

describe("ci.yml runs the .NET tests when a deploy file changes", () => {
  it("finds the deploy files the .NET tests read", () => {
    expect(deployFiles()).toEqual(
      expect.arrayContaining([
        "deploy/docker-compose.yml",
        "deploy/docker-compose.apps.yml",
        "deploy/demo/docker-compose.yml",
        "deploy/Dockerfile.api",
      ]),
    );
  });

  it("reports every deploy file for a filter that does not cover deploy/", () => {
    expect(unmatched(deployFiles(), ["src/**", "tests/**"])).toEqual(deployFiles());
  });

  it("matches every file under deploy/ with the backend filter", () => {
    expect(unmatched(deployFiles(), filterPatterns("backend"))).toEqual([]);
  });

  it("gates the Windows tests and the full .NET suite on that filter", () => {
    expect(record(changes["outputs"], "jobs.changes.outputs")["backend"]).toBe("${{ steps.filter.outputs.backend }}");
    expect(record(jobs["windows-verify"], "jobs.windows-verify")["if"]).toContain(BACKEND_CONDITION);

    const fullSuite = steps(record(jobs["ubuntu-build-and-test"], "jobs.ubuntu-build-and-test")).find((s) =>
      String(s["run"]).includes("dotnet test RoleRadar.sln"),
    );
    expect(fullSuite?.["if"]).toContain(BACKEND_CONDITION);
  });
});
