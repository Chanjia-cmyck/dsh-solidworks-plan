/**
 * Local smoke test for dsh-solidworks: does not need DSH.
 * Usage: node _smoke.mjs
 */
const plugin = await import(new URL('./index.js', import.meta.url).href)

const failures = []
const check = (ok, message) => {
  if (ok) console.log(`ok   ${message}`)
  else {
    failures.push(message)
    console.log(`FAIL ${message}`)
  }
}

check(plugin.name === 'dsh-solidworks-plan', `plugin name is ${plugin.name}`)
check(Array.isArray(plugin.inject) || typeof plugin.inject === 'object', 'inject declared')
check(typeof plugin.apply === 'function', 'apply exported')

const tools = []
let providerFactory
const ctx = {
  skills: {
    registerProvider(factory) {
      providerFactory = factory
      return () => {}
    },
  },
  tools: {
    register(definition) {
      tools.push(definition)
      return () => {}
    },
  },
}

plugin.apply(ctx)

check(tools.length === 3, `three tools registered (got ${tools.length})`)
for (const tool of tools) {
  check(typeof tool.name === 'string' && /^[a-z0-9]+(?:_[a-z0-9]+)*$/.test(tool.name), `tool name ${tool.name}`)
  check(typeof tool.description === 'string' && tool.description.length > 40, `${tool.name} description`)
  check(tool.parameters && tool.parameters.type === 'object', `${tool.name} parameters is a JSON schema object`)
  check(tool.output && typeof tool.output.render === 'function', `${tool.name} output.render`)
  check(typeof tool.execute === 'function', `${tool.name} execute`)
}

const provider = providerFactory()
check(provider && typeof provider.list === 'function' && typeof provider.get === 'function', 'provider shape')
const candidates = await provider.list()
check(candidates.length === 2, `two skill candidates (got ${candidates.length})`)
for (const candidate of candidates) {
  check(/^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(candidate.name), `kebab-case skill ${candidate.name}`)
  check(candidate.rank === 600, `${candidate.name} rank 600`)
  check(candidate.source === 'bundled', `${candidate.name} source bundled`)
  check(candidate.resourceBase && candidate.locator, `${candidate.name} resourceBase + locator`)
  const skill = await provider.get(candidate.name)
  check(skill.name === candidate.name, `${candidate.name} get() name matches`)
  check(typeof skill.content === 'string' && skill.content.length > 500, `${candidate.name} body loaded`)
}

if (failures.length > 0) {
  console.log(`\n${failures.length} failure(s)`)
  process.exit(1)
}
console.log('\nall checks ok')