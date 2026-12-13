import { readFile, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";

const corePath = new URL("../server/dandanplay-relay/relay-core.mjs", import.meta.url);
const adapterPath = new URL("../server/dandanplay-relay/esa/index.mjs", import.meta.url);
const outputPath = new URL("../server/dandanplay-relay/esa/standalone.mjs", import.meta.url);

const [coreSource, adapterSource] = await Promise.all([
  readFile(corePath, "utf8"),
  readFile(adapterPath, "utf8"),
]);
const core = coreSource.replace(/^export (?=(?:async )?function )/gm, "");
const adapter = adapterSource
  .replace(/^import \{ handleRelayRequest \} from "\.\.\/relay-core\.mjs";\r?\n/, "")
  .replace("export default {", "const esaAdapter = {");
const generated = `// GENERATED FILE - do not edit directly.\n` +
  `// Source: relay-core.mjs + esa/index.mjs. Regenerate with node scripts/build-relay-standalone.mjs.\n` +
  `// Self-contained Alibaba Cloud ESA Edge Routine; credentials belong only in encrypted environment variables.\n` +
  core.trimEnd() + "\n\n" + adapter.trimEnd() + "\n\nexport default esaAdapter;\n";
const normalized = generated.replace(/\r\n/g, "\n");

if (process.argv.includes("--check")) {
  let current = "";
  try { current = (await readFile(outputPath, "utf8")).replace(/\r\n/g, "\n"); } catch { /* reported below */ }
  if (current !== normalized) {
    console.error("esa/standalone.mjs is stale; run node scripts/build-relay-standalone.mjs");
    process.exitCode = 1;
  } else {
    console.log("ESA standalone relay is synchronized with relay-core.mjs.");
  }
} else {
  await writeFile(outputPath, normalized, "utf8");
  console.log(`Generated ${fileURLToPath(outputPath)}`);
}
