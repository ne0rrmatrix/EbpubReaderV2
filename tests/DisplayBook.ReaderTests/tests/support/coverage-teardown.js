import fs from "node:fs/promises";
import path from "node:path";
import MCR from "monocart-coverage-reports";
import { coverageOptions, readerSource, repoRoot } from "./coverage-options.js";

export default async function globalTeardown() {
    await MCR(coverageOptions).generate();

    // SonarQube Cloud's LCOV import couldn't resolve the source path the report writes ("Could not
    // resolve 1 file paths"), so EpubText.js showed as wholly uncovered: the report writes it relative
    // to the folder the tests run from, and the .NET scanner resolves a relative path from the
    // module's own folder (src/DisplayBook.Viewer). An absolute path, with forward slashes (the
    // backslashes the report writes on Windows didn't resolve either), names the file wherever it's read.
    const source = path.join(repoRoot, readerSource).replaceAll("\\", "/");
    const lcov = path.join(coverageOptions.outputDir, "lcov.info");
    const text = await fs.readFile(lcov, "utf8");
    await fs.writeFile(lcov, text.replace(/^SF:.*$/gmu, `SF:${source}`));
}
