import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

test('signup flow requires explicit OTP entry and never depends on previewCode', async () => {
  const source = await readFile('server/src/Lucky5.Api/wwwroot/js/game.js', 'utf8');
  assert.match(source, /doVerifyOtp\(pendingSignup\.username, otpCode\)/);
  assert.match(source, /auth-verify-otp/);
  assert.doesNotMatch(source, /const previewCode = signup\?\.otp\?\.previewCode/);
});

test('OTP controls exist in the auth page', async () => {
  const source = await readFile('server/src/Lucky5.Api/wwwroot/index.html', 'utf8');
  assert.match(source, /id="otp-panel"/);
  assert.match(source, /id="auth-verify-otp"/);
  assert.match(source, /id="auth-resend-otp"/);
});


test('OTP validation accepts a numeric code and clears mode state', async () => {
  const source = await readFile('server/src/Lucky5.Api/wwwroot/js/game.js', 'utf8');
  assert.match(source, /!\/\^\\d\{4,8\}\$\/\.test\(otpCode\)/);
  assert.match(source, /pendingSignup = null;[\\s\\S]*showOtpPanel\(false\)/);
});
