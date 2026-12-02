import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { t } from '../../shell/i18n/t';
import { EmptyGrid } from './EmptyGrid';

describe('EmptyGrid', () => {
  it('shows the title, the hint and a New button that creates a record', async () => {
    const onNew = vi.fn();
    render(<EmptyGrid onNew={onNew} />);
    expect(screen.getByRole('heading', { name: t('apps.views.emptyTitle') })).toBeInTheDocument();
    expect(screen.getByText(t('apps.views.emptyHintNew'))).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: t('apps.views.new') }));
    expect(onNew).toHaveBeenCalledOnce();
  });

  it('has no New button and no hint about creating without the right to create', () => {
    render(<EmptyGrid />);
    expect(screen.getByText(t('apps.views.emptyHint'))).toBeInTheDocument();
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });

  it('keeps the illustration out of the accessibility tree', () => {
    const { container } = render(<EmptyGrid />);
    expect(container.querySelector('svg')).toHaveAttribute('aria-hidden', 'true');
  });
});
