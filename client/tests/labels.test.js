import { expect, test } from 'vitest'
import { eventText } from '../src/lib/labels'

test('audit codes are shown in words, unknown ones as they are', () => {
  expect(eventText('limit.create')).toBe('سقف ساخته شد')
  expect(eventText('user.password')).toBe('رمز کاربر عوض شد')
  expect(eventText('something.new')).toBe('something.new')
})
