import { ApiError, type Credentials } from '@/lib/api'

export const minPasswordLength = 12

/** Messages by field; `form` holds one that belongs to no field. */
export type FieldErrors = Record<string, string>

/** Why a request failed: what the server says of each field, else its reason and what to do about it. */
export function errorsOf(error: Error | null): FieldErrors {
  if (!error) return {}
  if (!(error instanceof ApiError)) return { form: 'Couldn’t reach the server. Try again.' }
  const fields = Object.entries(error.errors)
  if (fields.length > 0) return Object.fromEntries(fields.map(([field, messages]) => [field, messages.join(' ')]))
  const reason = error.title?.replace(/[.!?]?$/, '.') ?? 'That didn’t work. Try again.'
  return { form: error.detail ? `${reason} ${error.detail}` : reason }
}

/** The same in one line, for a row of a table. */
export const reasonOf = (error: Error | null) => Object.values(errorsOf(error)).join(' ')

/** What is wrong with a new account's name and password before they are sent. */
export function checkCredentials({ userName, password }: Credentials): FieldErrors {
  const errors: FieldErrors = {}
  if (!userName.trim()) errors.userName = 'Enter a user name.'
  if (password.length < minPasswordLength) errors.password = `Use at least ${minPasswordLength} characters.`
  return errors
}
