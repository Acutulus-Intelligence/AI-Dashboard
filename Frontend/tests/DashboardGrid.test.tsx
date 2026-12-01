import { act, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import DashboardGrid from '../src/features/sections/DashboardGrid';

const mocks = vi.hoisted(() => ({ getDashboard: vi.fn() }));

const grid = vi.hoisted(() => ({
  props: null as null | { cols?: number; layout?: Array<{ i: string; w: number }> },
}));

const resizeObservers = vi.hoisted(() => [] as Array<{ emit: (width: number) => void }>);

vi.mock('../src/lib/api/dashboards', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../src/lib/api/dashboards')>();
  return { ...actual, getDashboard: mocks.getDashboard };
});

vi.mock('react-router-dom', async (importOriginal) => {
  const actual = await importOriginal<typeof import('react-router-dom')>();
  return { ...actual, useNavigate: () => vi.fn() };
});

vi.mock('../src/features/store/useAuth', () => ({
  useAuth: () => ({ user: null }),
}));

vi.mock('react-grid-layout/legacy', () => ({
  default: (props: {
    children: React.ReactNode;
    cols?: number;
    layout?: Array<{ i: string; w: number }>;
  }) => {
    grid.props = props;
    return <div>{props.children}</div>;
  },
}));

class ResizeObserverMock {
  private callback: (entries: Array<{ contentRect: { width: number } }>) => void;

  constructor(callback: (entries: Array<{ contentRect: { width: number } }>) => void) {
    this.callback = callback;
    resizeObservers.push(this);
  }

  observe() {}
  unobserve() {}
  disconnect() {}

  emit(width: number) {
    this.callback([{ contentRect: { width } }]);
  }
}

describe('DashboardGrid text editing', () => {
  beforeEach(() => {
    resizeObservers.length = 0;
    grid.props = null;
    vi.stubGlobal('ResizeObserver', ResizeObserverMock);
    mocks.getDashboard.mockResolvedValue({
      id: 'dashboard-1',
      name: 'Dashboard',
      ownerId: 'owner-1',
      autoRefreshEnabled: false,
      widgets: [
        {
          id: 'text-1',
          widgetType: 1,
          textContent: 'Hello',
          textVariant: 1,
          textHorizontalAlign: 1,
          textVerticalAlign: 1,
          positionX: 0,
          positionY: 0,
          width: 3,
          height: 1,
        },
      ],
    });
  });

  afterEach(() => {
    resizeObservers.length = 0;
    grid.props = null;
    vi.unstubAllGlobals();
  });

  it('clears the editing text id when edit mode turns off', async () => {
    const view = render(<DashboardGrid dashboardId="dashboard-1" editMode />);
    const text = await screen.findByText('Hello');

    fireEvent.mouseDown(text);
    expect(screen.getByDisplayValue('Hello')).toBeInTheDocument();

    view.rerender(<DashboardGrid dashboardId="dashboard-1" editMode={false} />);
    expect(screen.queryByDisplayValue('Hello')).not.toBeInTheDocument();

    view.rerender(<DashboardGrid dashboardId="dashboard-1" editMode />);
    expect(screen.queryByDisplayValue('Hello')).not.toBeInTheDocument();
    expect(screen.getByText('Hello')).toBeInTheDocument();
  });

  it('collapses to a single full-width column on a phone-width container', async () => {
    render(<DashboardGrid dashboardId="dashboard-1" editMode={false} />);
    await screen.findByText('Hello');

    expect(grid.props?.cols).toBe(12);
    expect(grid.props?.layout?.[0]).toMatchObject({ i: 'text-1', w: 3 });

    act(() => resizeObservers.at(-1)?.emit(390));

    expect(grid.props?.cols).toBe(1);
    expect(grid.props?.layout?.[0]).toMatchObject({ i: 'text-1', x: 0, w: 1 });
  });
});
