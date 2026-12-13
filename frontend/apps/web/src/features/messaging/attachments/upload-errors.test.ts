import { describe, expect, it } from 'vitest';
import { ApiError } from '@/shared/http';
import { uploadFailure } from './upload-errors';

describe('uploadFailure', () => {
  it.each([
    [413, 'files.too_large', 'tooLarge', true],
    [400, 'files.name_invalid', 'nameInvalid', true],
    [409, 'files.quota_exceeded', 'quotaExceeded', false],
    [404, 'files.not_found', 'rejected', true],
    [409, 'files.type_mismatch', 'typeMismatch', true],
    [409, 'files.scan_pending', 'stillChecking', false],
    [403, 'auth.forbidden', 'forbidden', true],
    [503, 'cell.unavailable', 'unavailable', false],
    [500, 'server.error', 'uploadFailed', false],
  ])('UploadFailure_When%s_%s_Is%s', (status, code, key, final) => {
    expect(uploadFailure(new ApiError(status, code))).toMatchObject({ key, final });
  });

  it('UploadFailure_WhenRateLimited_CarriesTheRetryAfterSeconds', () => {
    expect(uploadFailure(new ApiError(429, 'files.rate_limited', 42))).toEqual({
      key: 'rateLimited',
      seconds: 42,
      final: false,
    });
  });

  it('UploadFailure_WhenRetryAfterIsHuge_IsCapped', () => {
    expect(uploadFailure(new ApiError(429, 'files.rate_limited', 10_000_000))).toMatchObject({
      seconds: 3600,
    });
  });

  it('UploadFailure_WhenNotAnApiError_IsAGenericFailureThatCanBeRetried', () => {
    expect(uploadFailure(new TypeError('network'))).toEqual({ key: 'uploadFailed', final: false });
  });
});
