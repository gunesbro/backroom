import { cleanup, createEvent, fireEvent, render, screen, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Locale } from '@backroom/i18n';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import type { Channel } from '../api';
import { PersonalSections, type BuiltinExtras } from './personal-sidebar';
import type { SidebarActions } from './sidebar-actions';
import { defaultSections, DEFAULT_PREFS, type SidebarPrefs, type SidebarSection } from './types';

afterEach(cleanup);

const channel = (
  id: string,
  prefs: Partial<SidebarPrefs> = {},
  kind: Channel['kind'] = 'public_channel',
): Channel => ({
  id,
  name: id,
  createdAt: '2026-11-20T09:00:00Z',
  kind,
  prefs: { ...DEFAULT_PREFS, ...prefs },
});
const atlas: SidebarSection = {
  id: 's-atlas',
  kind: 'custom',
  name: 'Proje Atlas',
  position: 2,
  collapsed: false,
  show: 'all',
  sort: 'recent',
  maxItems: null,
};
const extras: BuiltinExtras = { actions: null, footer: null };

function fakeActions(): { [K in keyof SidebarActions]: ReturnType<typeof vi.fn> } {
  return {
    star: vi.fn(),
    mute: vi.fn(),
    unmute: vi.fn(),
    hide: vi.fn(),
    moveToSection: vi.fn(),
    createSection: vi.fn(() => Promise.resolve(true)),
    renameSection: vi.fn(() => Promise.resolve(true)),
    deleteSection: vi.fn(),
    changeSection: vi.fn(),
    moveSection: vi.fn(),
    collapseAll: vi.fn(),
  };
}

function setup({
  conversations = [
    channel('general'),
    channel('duyurular'),
    channel('rastgele', { muted: true }),
    channel('veli', {}, 'dm'),
  ],
  sections = [...defaultSections(), atlas],
  locale = 'en',
  error,
  activity = new Set<string>(),
}: {
  conversations?: Channel[];
  sections?: SidebarSection[];
  locale?: Locale;
  error?: unknown;
  activity?: ReadonlySet<string>;
} = {}) {
  const actions = fakeActions();
  const onSelect = vi.fn();
  const result = render(
    <LocaleProvider locale={locale}>
      <PersonalSections
        sections={sections}
        conversations={conversations}
        selectedId={undefined}
        activity={activity}
        describe={(item) => ({ title: item.name, people: undefined })}
        onSelect={onSelect}
        actions={actions as unknown as SidebarActions}
        error={error}
        onDismissError={vi.fn()}
        channels={extras}
        directMessages={extras}
      />
    </LocaleProvider>,
  );
  return { actions, onSelect, ...result };
}

/** Reaches a row's menu the way a keyboard does: focus the row (which mounts its menu button), then open it. */
function openRowMenu(name: string) {
  const row = screen.getByRole('button', { name: new RegExp(`^${name}`) });
  fireEvent.focus(row);
  const trigger = screen.getByRole('button', { name: `Options for ${name}` });
  fireEvent.keyDown(trigger, { key: 'ArrowDown' });
  return within(screen.getByRole('menu'));
}

const choose = (item: HTMLElement) => {
  fireEvent.keyDown(item, { key: 'Enter' });
};

describe('Sections', () => {
  it('Sections_WithAPersonalSection_DrawsItsHeadingBetweenTheBuiltInOnes', () => {
    setup();

    const headings = screen.getAllByRole('heading', { level: 2 }).map((heading) => heading.textContent);
    expect(headings).toEqual(['Channels', 'Direct messages', 'Proje Atlas']);
  });

  it('Collapse_ClickingTheHeading_AsksToCollapseTheSection', () => {
    const { actions } = setup();

    fireEvent.click(screen.getByRole('button', { name: 'Channels' }));

    expect(actions.changeSection).toHaveBeenCalledWith('channels', { collapsed: true });
  });

  it('Collapse_ACollapsedSection_StillShowsUnreadConversations', () => {
    const sections = defaultSections().map((section) =>
      section.id === 'channels' ? { ...section, collapsed: true } : section,
    );
    setup({ sections, activity: new Set(['duyurular']) });

    expect(screen.getByRole('button', { name: /duyurular/ })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'general' })).not.toBeInTheDocument();
  });

  it('MutedRow_IsMarkedAndSortedLast', () => {
    setup();

    const rows = within(screen.getAllByRole('list')[0] as HTMLElement).getAllByRole('button');
    expect(rows.map((row) => row.textContent)).toEqual(['#general', '#duyurular', '#rastgeleMuted']);
  });

  it('SectionMenu_ChoosingUnreadOnlyAndALimit_AsksTheServerThroughTheActions', () => {
    const { actions } = setup();
    const trigger = screen.getByRole('button', { name: 'Direct messages options' });

    fireEvent.keyDown(trigger, { key: 'ArrowDown' });
    choose(screen.getByRole('menuitemradio', { name: 'Unread only' }));
    fireEvent.keyDown(screen.getByRole('button', { name: 'Direct messages options' }), { key: 'ArrowDown' });
    choose(screen.getByRole('menuitemradio', { name: '15' }));

    expect(actions.changeSection).toHaveBeenNthCalledWith(1, 'dms', { show: 'unread' });
    expect(actions.changeSection).toHaveBeenNthCalledWith(2, 'dms', { maxItems: 15 });
  });

  it('SectionMenu_ForTheBuiltInDms_ChecksTheDefaultLimit', () => {
    setup();

    fireEvent.keyDown(screen.getByRole('button', { name: 'Direct messages options' }), { key: 'ArrowDown' });

    expect(screen.getByRole('menuitemradio', { name: '5' })).toHaveAttribute('aria-checked', 'true');
  });

  it('SectionMenu_OnABuiltInSection_OffersNoRenameOrDelete', () => {
    setup();

    fireEvent.keyDown(screen.getByRole('button', { name: 'Channels options' }), { key: 'ArrowDown' });

    expect(screen.queryByRole('menuitem', { name: 'Delete section' })).not.toBeInTheDocument();
    expect(screen.queryByRole('menuitem', { name: 'Rename section…' })).not.toBeInTheDocument();
  });

  it('SectionMenu_OnAPersonalSection_DeletesAndMovesIt', () => {
    const { actions } = setup();

    fireEvent.keyDown(screen.getByRole('button', { name: 'Proje Atlas options' }), { key: 'ArrowDown' });
    choose(screen.getByRole('menuitem', { name: 'Move up' }));
    fireEvent.keyDown(screen.getByRole('button', { name: 'Proje Atlas options' }), { key: 'ArrowDown' });
    choose(screen.getByRole('menuitem', { name: 'Delete section' }));

    expect(actions.moveSection).toHaveBeenCalledWith('s-atlas', -1);
    expect(actions.deleteSection).toHaveBeenCalledWith('s-atlas');
  });

  it('SectionMenu_CreateSection_AsksForTheNameAndCreatesIt', () => {
    const { actions } = setup();

    fireEvent.keyDown(screen.getByRole('button', { name: 'Channels options' }), { key: 'ArrowDown' });
    choose(screen.getByRole('menuitem', { name: 'Create new section…' }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Section name' }), {
      target: { value: '  Design  ' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));

    expect(actions.createSection).toHaveBeenCalledWith('Design', undefined);
  });

  it('SectionNameDialog_WithAnEmptyName_ShowsAnErrorAndCreatesNothing', () => {
    const { actions } = setup();

    fireEvent.keyDown(screen.getByRole('button', { name: 'Channels options' }), { key: 'ArrowDown' });
    choose(screen.getByRole('menuitem', { name: 'Create new section…' }));
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));

    expect(screen.getByRole('alert')).toHaveTextContent('The name must be 1 to 80 characters long.');
    expect(actions.createSection).not.toHaveBeenCalled();
  });

  it('SectionMenu_Rename_StartsFromTheCurrentName', () => {
    const { actions } = setup();

    fireEvent.keyDown(screen.getByRole('button', { name: 'Proje Atlas options' }), { key: 'ArrowDown' });
    choose(screen.getByRole('menuitem', { name: 'Rename section…' }));
    const input = screen.getByRole<HTMLInputElement>('textbox', { name: 'Section name' });
    expect(input.value).toBe('Proje Atlas');
    fireEvent.change(input, { target: { value: 'Atlas 2' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    expect(actions.renameSection).toHaveBeenCalledWith('s-atlas', 'Atlas 2');
  });
});

describe('Conversation menu', () => {
  it('Menu_MovingToASectionWithTheKeyboard_AsksToMoveTheConversation', () => {
    const { actions } = setup();

    choose(openRowMenu('general').getByRole('menuitemradio', { name: 'Proje Atlas' }));

    expect(actions.moveToSection).toHaveBeenCalledWith('general', 's-atlas');
  });

  it('Menu_ForAConversationInAPersonalSection_OffersRemovingItFromThere', () => {
    const { actions } = setup({ conversations: [channel('general', { sectionId: 's-atlas' })] });

    const menu = openRowMenu('general');
    expect(menu.getByRole('menuitemradio', { name: 'Proje Atlas' })).toHaveAttribute('aria-checked', 'true');
    choose(menu.getByRole('menuitem', { name: 'Remove from section' }));

    expect(actions.moveToSection).toHaveBeenCalledWith('general', null);
  });

  it('Menu_NewSection_CreatesTheSectionAndMovesTheConversationIntoIt', () => {
    const { actions } = setup();

    choose(openRowMenu('general').getByRole('menuitem', { name: 'Create new section…' }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Section name' }), { target: { value: 'Design' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));

    expect(actions.createSection).toHaveBeenCalledWith('Design', 'general');
  });

  it('Menu_StarMuteAndHide_CallTheActions', () => {
    const { actions } = setup();

    choose(openRowMenu('general').getByRole('menuitem', { name: 'Star' }));
    choose(openRowMenu('general').getByRole('menuitem', { name: 'Until I unmute' }));
    choose(openRowMenu('general').getByRole('menuitem', { name: 'Hide from sidebar' }));

    expect(actions.star).toHaveBeenCalledWith('general', true);
    expect(actions.mute).toHaveBeenCalledWith('general', 'forever');
    expect(actions.hide).toHaveBeenCalledWith('general');
  });

  it('Menu_ForAMutedConversation_OffersUnmuteInsteadOfTheDurations', () => {
    const { actions } = setup();

    const menu = openRowMenu('rastgele');
    expect(menu.queryByRole('menuitem', { name: '1 hour' })).not.toBeInTheDocument();
    choose(menu.getByRole('menuitem', { name: 'Unmute' }));

    expect(actions.unmute).toHaveBeenCalledWith('rastgele');
  });

  it('Menu_ForAStarredConversation_OffersRemovingTheStar', () => {
    const { actions } = setup({ conversations: [channel('general', { starred: true })] });

    choose(openRowMenu('general').getByRole('menuitem', { name: 'Remove star' }));

    expect(actions.star).toHaveBeenCalledWith('general', false);
  });

  it('Menu_BeforeTheRowIsReached_IsNotMounted', () => {
    setup();

    expect(screen.queryByRole('button', { name: /^Options for/ })).not.toBeInTheDocument();
  });
});

describe('Context menu', () => {
  it('ContextMenu_RightClickOnARow_OpensTheRowMenuInsteadOfTheBrowsersAndEscapeClosesIt', () => {
    const { actions } = setup();
    const li = screen.getByRole('button', { name: 'general' }).closest('li') as HTMLElement;
    const event = createEvent.contextMenu(li);

    fireEvent(li, event);

    expect(event.defaultPrevented).toBe(true);
    const menu = within(screen.getByRole('menu'));
    fireEvent.keyDown(screen.getByRole('menu'), { key: 'Escape' });
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    fireEvent.contextMenu(li);
    choose(within(screen.getByRole('menu')).getByRole('menuitem', { name: 'Star' }));
    expect(actions.star).toHaveBeenCalledWith('general', true);
    expect(menu).toBeDefined();
  });

  it('ContextMenu_RightClickOutsideARow_IsLeftToTheBrowser', () => {
    setup();
    const event = createEvent.contextMenu(screen.getByRole('heading', { name: 'Channels' }));

    fireEvent(screen.getByRole('heading', { name: 'Channels' }), event);

    expect(event.defaultPrevented).toBe(false);
  });
});

describe('Drag and drop', () => {
  const dataTransfer = () => {
    const data = new Map<string, string>();
    return {
      setData: (type: string, value: string) => data.set(type, value),
      getData: (type: string) => data.get(type) ?? '',
      get types() {
        return [...data.keys()];
      },
      effectAllowed: 'none',
      dropEffect: 'none',
    };
  };

  it('Drop_OnAPersonalSection_MovesTheConversationIntoIt', () => {
    const { actions } = setup();
    const transfer = dataTransfer();
    const row = screen.getByRole('button', { name: 'general' }).closest('li') as HTMLElement;
    const target = screen.getByRole('region', { name: 'Proje Atlas' });

    fireEvent.dragStart(row, { dataTransfer: transfer });
    fireEvent.dragOver(target, { dataTransfer: transfer });
    fireEvent.drop(target, { dataTransfer: transfer });

    expect(actions.moveToSection).toHaveBeenCalledWith('general', 's-atlas');
  });

  it('Drop_OnABuiltInSection_TakesTheConversationOutOfItsPersonalSection', () => {
    const { actions } = setup({ conversations: [channel('general', { sectionId: 's-atlas' })] });
    const transfer = dataTransfer();
    const row = screen.getByRole('button', { name: 'general' }).closest('li') as HTMLElement;

    fireEvent.dragStart(row, { dataTransfer: transfer });
    fireEvent.drop(screen.getByRole('region', { name: 'Channels' }), { dataTransfer: transfer });

    expect(actions.moveToSection).toHaveBeenCalledWith('general', null);
  });

  it('DragOver_WithSomethingElse_IsNotAccepted', () => {
    setup();
    const target = screen.getByRole('region', { name: 'Proje Atlas' });
    const event = createEvent.dragOver(target, {
      dataTransfer: { ...dataTransfer(), types: ['text/plain'] },
    });

    fireEvent(target, event);

    expect(event.defaultPrevented).toBe(false);
  });
});

describe('Errors', () => {
  it('Error_SectionLimit_IsToldInThePersonsLanguage', () => {
    setup({ error: new ApiError(409, 'messaging.section_limit'), locale: 'tr' });

    expect(screen.getByRole('alert')).toHaveTextContent('En fazla 50 bölümün olabilir.');
  });

  it('Error_RateLimited_NamesHowLongToWait', () => {
    setup({ error: new ApiError(429, 'messaging.rate_limited', 30) });

    expect(screen.getByRole('alert')).toHaveTextContent('Try again in');
  });

  it('Error_Unknown_IsTheGenericText', () => {
    setup({ error: new Error('boom') });

    expect(screen.getByRole('alert')).toHaveTextContent('Something went wrong. Try again.');
  });
});

describe('Turkish', () => {
  it('Menu_InTurkish_UsesTheDesignTexts', () => {
    setup({ locale: 'tr' });

    fireEvent.keyDown(screen.getByRole('button', { name: 'Doğrudan mesajlar seçenekleri' }), {
      key: 'ArrowDown',
    });

    expect(screen.getByRole('group', { name: 'Göster' })).toBeInTheDocument();
    expect(screen.getByRole('menuitemradio', { name: 'Yalnızca okunmamışlar' })).toBeInTheDocument();
    expect(screen.getByRole('menuitemradio', { name: 'Ada göre (A–Z)' })).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Tüm bölümleri daralt' })).toBeInTheDocument();
  });
});

describe('Accessibility', () => {
  it('Sidebar_WithSectionsAndAnOpenMenu_HasNoAxeViolations', async () => {
    setup({ conversations: [channel('general', { starred: true }), channel('rastgele', { muted: true })] });
    openRowMenu('general');

    const result = await axe.run(document.body, { rules: { region: { enabled: false } } });

    expect(result.violations.map((violation) => violation.id)).toEqual([]);
  });
});
