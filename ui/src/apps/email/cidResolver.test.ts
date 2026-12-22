import { renderHook, waitFor } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { createElement, type ReactNode } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { onPath } from '../../admin/security/testSupport';
import { Providers } from '../../renderers/classic/form/formTestSupport';
import { server } from '../../test/server';
import { mockApps } from '../testSupport';
import { useCidResolver } from './cidResolver';

const EMAIL = 'eeeeeeee-0000-0000-0000-000000000001';
const ids = ['f0000000-0000-0000-0000-000000000001', 'f0000000-0000-0000-0000-000000000002', 'f0000000-0000-0000-0000-000000000003'];

const wrapper = ({ children }: { children: ReactNode }) => createElement(Providers, null, children);

describe('useCidResolver', () => {
  let created: number;
  const revoked: string[] = [];
  const filters: string[] = [];
  beforeEach(() => {
    created = 0;
    revoked.length = 0;
    filters.length = 0;
    URL.createObjectURL = vi.fn(() => `blob:${++created}`);
    URL.revokeObjectURL = vi.fn((url: string) => void revoked.push(url));
    mockApps();
    server.use(
      http.get('*/api/data/v9.2/activitymimeattachments', ({ request }) => {
        filters.push(new URL(request.url).searchParams.get('$filter') ?? '');
        return HttpResponse.json({
          value: [
            { activitymimeattachmentid: ids[0], attachmentcontentid: '<img1@x>', mimetype: 'image/png' },
            { activitymimeattachmentid: ids[1], attachmentcontentid: 'img2@x', mimetype: 'image/gif' },
            // Not a raster image: never turned into a URL of the application's origin.
            { activitymimeattachmentid: ids[2], attachmentcontentid: 'svg@x', mimetype: 'image/svg+xml' },
          ],
        });
      }),
      ...ids.map((id) => onPath('get', `activitymimeattachments(${id})`, () => HttpResponse.json({ body: btoa('x'), filename: 'a', mimetype: 'image/png' }))),
    );
  });

  it('maps a content id, with or without angle brackets, to a blob URL and revokes it on unmount', async () => {
    const { result, unmount } = renderHook(() => useCidResolver(EMAIL), { wrapper });
    await waitFor(() => expect(result.current('img1@x')).toMatch(/^blob:/));
    expect(result.current('<img1@x>')).toBe(result.current('img1@x'));
    expect(result.current('img1%40x')).toBe(result.current('img1@x'));
    expect(result.current('img2@x')).toMatch(/^blob:/);
    expect(result.current('svg@x')).toBeUndefined();
    expect(result.current('other@x')).toBeUndefined();
    expect(filters).toEqual([`_objectid_value eq ${EMAIL} and attachmentcontentid ne null`]);
    const resolve = result.current;
    unmount();
    expect(revoked.sort()).toEqual(['blob:1', 'blob:2']);
    expect(resolve('img1@x')).toMatch(/^blob:/);
  });

  it('reads nothing without an email, with a stable function', async () => {
    const { result, rerender } = renderHook(() => useCidResolver(undefined), { wrapper });
    await waitFor(() => expect(result.current).toBeDefined());
    const first = result.current;
    rerender();
    expect(result.current).toBe(first);
    expect(first('img1@x')).toBeUndefined();
    expect(filters).toEqual([]);
  });
});
