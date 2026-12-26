export default [
  {
    files: ['**/*.{js,mjs,jsx}'],
    languageOptions: { parserOptions: { ecmaFeatures: { jsx: true } } },
    rules: {
      'no-dupe-keys': 'error',
      'no-duplicate-case': 'error',
      'no-unreachable': 'error',
      'no-const-assign': 'error',
      'no-unsafe-finally': 'error',
      'no-async-promise-executor': 'error',
    },
  },
  { ignores: ['**/dist/**', '**/bin/**', '**/obj/**'] },
]
