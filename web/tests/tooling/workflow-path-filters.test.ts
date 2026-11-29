// @vitest-environment node
import { readdirSync, readFileSync } from "node:fs";
import { posix, resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { parse } from "yaml";

// .NET tests read the files under deploy/: the Architecture and Unit tests parse the compose files and Dockerfiles, and
// every Testcontainers fixture (Contract and Integration) takes its Mongo image from deploy/docker-compose.yml. ci.yml
// runs those tests only when the `backend` path filter matches, so a deploy file the filter misses merges green and
// leaves main broken. A compose-only Mongo tag bump did exactly that.

const repoRoot = resolve(__dirname, "../../..");
const BACKEND_CONDITION = "needs.changes.outputs.backend == 'true'";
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
