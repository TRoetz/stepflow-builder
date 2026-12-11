// postbuild step (npm run build -> postbuild): place the built UI where the
// backend's single-process mode serves it. Program.cs serves {CWD}/dist and
// start.ps1 launches the backend with CWD=StepFunctionsApp/, so the bundle has
// to land in StepFunctionsApp/dist. Setups that serve StepFlow-UI/dist
// directly (docker-example nginx) skip the copy when the backend project is
// not a sibling of the UI folder.
import { cpSync, existsSync, rmSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const uiRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const dist = join(uiRoot, 'dist');
const backendRoot = resolve(uiRoot, '..', 'StepFunctionsApp');
const target = join(backendRoot, 'dist');

if (!existsSync(join(dist, 'index.html'))) {
  console.error('copy-dist: nothing to copy - dist/index.html missing (run vite build first)');
  process.exit(1);
}
if (!existsSync(backendRoot)) {
  console.log('copy-dist: StepFunctionsApp not a sibling of the UI folder; skipping copy');
  process.exit(0);
}

// Mirror, not merge: stale hashed assets from previous builds must go away.
rmSync(target, { recursive: true, force: true });
cpSync(dist, target, { recursive: true });
console.log(`copy-dist: synced ${dist} -> ${target}`);