import type { LanguageRegistration } from 'shiki'

/** Syntax highlighting for TQL code blocks (```tql). */
export const tql: LanguageRegistration = {
  name: 'tql',
  scopeName: 'source.tql',
  patterns: [
    { name: 'string.quoted.single.tql', begin: "'", end: "'(?!')" },
    { name: 'string.quoted.double.tql', begin: '"', end: '"(?!")' },
    { name: 'variable.other.quoted.tql', begin: '`', end: '`(?!`)' },
    { name: 'support.variable.builtin.tql', match: '@[A-Za-z_][A-Za-z0-9_]*' },
    { name: 'variable.other.computed.tql', match: '\\$[A-Za-z_][A-Za-z0-9_]*' },
    {
      name: 'keyword.control.tql',
      match: '(?i)\\b(and|or|not|like|ci_contains|matches|search|in|has|if|then|else|select|where|group|by|distinct)\\b',
    },
    { name: 'support.function.tql', match: '(?i)\\b(count|sum|avg|min|max|percentile|time)(?=\\s*\\()' },
    { name: 'constant.language.tql', match: '(?i)\\b(true|false|null)\\b' },
    { name: 'constant.numeric.tql', match: '\\b\\d+(\\.\\d+)?([eE][+-]?\\d+)?[smhd]?\\b' },
    { name: 'keyword.operator.tql', match: '!=|<>|<=|>=|=|<|>|[-+*/%]' },
  ],
}
