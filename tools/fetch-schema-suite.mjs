import { mkdir, writeFile } from 'node:fs/promises';

const revision = 'd69537acea93fd7481ad80ff3015d88ab0b13d5a';
const upstream = `https://raw.githubusercontent.com/json-schema-org/JSON-Schema-Test-Suite/${revision}/`;
const destination = new URL('../tests/Molde.Tests/Fixtures/Draft202012/', import.meta.url);
// Every file of the draft2020-12 directory, including the features Molde rejects,
// so the tests prove that unsupported keywords fail loudly instead of being skipped.
const cases = [
  'additionalProperties', 'allOf', 'anchor', 'anyOf', 'boolean_schema', 'const',
  'contains', 'content', 'default', 'defs', 'dependentRequired', 'dependentSchemas',
  'dynamicRef', 'enum', 'exclusiveMaximum', 'exclusiveMinimum', 'format',
  'if-then-else', 'infinite-loop-detection', 'items', 'maxContains', 'maximum',
  'maxItems', 'maxLength', 'maxProperties', 'minContains', 'minimum', 'minItems',
  'minLength', 'minProperties', 'multipleOf', 'not', 'oneOf', 'pattern',
  'patternProperties', 'prefixItems', 'properties', 'propertyNames', 'ref',
  'refRemote', 'required', 'type', 'unevaluatedItems', 'unevaluatedProperties',
  'uniqueItems', 'vocabulary',
];

async function download(path, output) {
  const response = await fetch(new URL(path, upstream), {
    redirect: 'error',
    signal: AbortSignal.timeout(15_000),
  });
  if (!response.ok || !response.body) {
    throw new Error(`${path}: HTTP ${response.status}`);
  }

  const chunks = [];
  let bytes = 0;
  for await (const chunk of response.body) {
    bytes += chunk.length;
    if (bytes > 256 * 1024) {
      throw new Error(`${path}: fixture exceeds 256 KiB`);
    }
    chunks.push(chunk);
  }
  await writeFile(new URL(output, destination), Buffer.concat(chunks));
}

await mkdir(destination, { recursive: true });
await download('LICENSE', 'LICENSE');
for (const name of cases) {
  await download(`tests/draft2020-12/${name}.json`, `${name}.json`);
}
