import type { Messages } from '@backroom/i18n';

// Turkish texts are taken verbatim from docs/design: Poll (the create dialog and the poll in the list) where it shows
// them; the design's time phrases ("Yarın 17:00'de kapanır") are put as "Kapanış: Yarın 17:00" because the Turkish
// suffix depends on how the time is read aloud. Every other text is a proposal the owner approves in review (listed
// in the pull request), marked below.
type Key =
  // From the design:
  | 'createTitle'
  | 'question'
  | 'options'
  | 'addOption'
  | 'multiple'
  | 'multipleHint'
  | 'anonymous'
  | 'anonymousHint'
  | 'results'
  | 'resultsHint'
  | 'resultsAfterVoting'
  | 'ends'
  | 'endsTomorrow'
  | 'cancel'
  | 'submit'
  | 'tagAnonymous'
  | 'tagClosed'
  | 'votedMany'
  // Proposals (not in the design):
  | 'menuLabel'
  | 'menuCreate'
  | 'questionPlaceholder'
  | 'optionLabel'
  | 'optionPlaceholder'
  | 'removeOption'
  | 'moveUp'
  | 'moveDown'
  | 'moved'
  | 'resultsAlways'
  | 'resultsAfterClosing'
  | 'endsNone'
  | 'endsHour'
  | 'endsWeek'
  | 'endsCustom'
  | 'endsCustomLabel'
  | 'endsHint'
  | 'errorQuestion'
  | 'errorQuestionLong'
  | 'errorOptionsFew'
  | 'errorOptionLong'
  | 'errorOptionDuplicate'
  | 'errorEndsInvalid'
  | 'errorEndsSoon'
  | 'errorEndsReason'
  | 'errorEndsFar'
  | 'errorThread'
  | 'errorUnavailable'
  | 'errorClosed'
  | 'errorHidden'
  | 'errorNotCreator'
  | 'errorGone'
  | 'errorVote'
  | 'votedOne'
  | 'noVotesYet'
  | 'closesAt'
  | 'closedAt'
  | 'hiddenAfterVoting'
  | 'hiddenAfterClosing'
  | 'withdraw'
  | 'closePoll'
  | 'closeTitle'
  | 'closeBody'
  | 'closeBodyAnonymous'
  | 'closeConfirm'
  | 'choicesSingle'
  | 'choicesMultiple'
  | 'optionResult'
  | 'optionResultHidden'
  | 'changed'
  | 'loading'
  | 'loadFailed'
  | 'retry'
  | 'showVoters'
  | 'hideVoters'
  | 'votersOf'
  | 'votersEmpty'
  | 'votersMore'
  | 'you'
  | 'closedNotice'
  | 'withdrawn';

export type PollMessageKey = Key;

export const pollMessages: Messages<Key> = {
  en: {
    createTitle: 'Create a poll',
    question: 'Question',
    options: 'Options',
    addOption: '+ Add option (up to 10)',
    multiple: 'Multiple choice',
    multipleHint: 'People can mark more than one option',
    anonymous: 'Anonymous voting',
    anonymousHint: 'Who voted for what is shown to nobody, you included',
    results: 'Results',
    resultsHint: 'Should the results be visible before voting?',
    resultsAfterVoting: 'Visible after voting',
    ends: 'Ends',
    endsTomorrow: 'Tomorrow 17:00',
    cancel: 'Cancel',
    submit: 'Send',
    tagAnonymous: 'Anonymous',
    tagClosed: 'Closed',
    votedMany: '{count} people voted',
    menuLabel: 'Add to the message',
    menuCreate: 'Poll',
    questionPlaceholder: 'What do you want to ask?',
    optionLabel: 'Option {number}',
    optionPlaceholder: 'Option {number}',
    removeOption: 'Remove option {number}',
    moveUp: 'Move option {number} up',
    moveDown: 'Move option {number} down',
    moved: 'Option moved to position {position} ({count} options).',
    resultsAlways: 'Always visible',
    resultsAfterClosing: 'Visible after the poll closes',
    endsNone: 'No end time (closes after 30 days)',
    endsHour: 'In 1 hour',
    endsWeek: 'In 1 week',
    endsCustom: 'Custom time…',
    endsCustomLabel: 'Ends at',
    endsHint: 'From 5 minutes to 90 days from now, in your time.',
    errorQuestion: 'Write a question.',
    errorQuestionLong: 'The question is at most 300 characters.',
    errorOptionsFew: 'Write at least 2 options.',
    errorOptionLong: 'An option is at most 100 characters.',
    errorOptionDuplicate: 'Two options are the same.',
    errorEndsInvalid: 'Enter a date and time.',
    errorEndsSoon: 'Choose an end at least 5 minutes from now.',
    errorEndsReason: 'Choose a valid end time.',
    errorEndsFar: 'Choose an end within the next 90 days.',
    errorThread: 'A poll cannot be created in a thread.',
    errorUnavailable: 'Polls are not available right now.',
    errorClosed: 'This poll is closed.',
    errorHidden: 'The results are not visible yet.',
    errorNotCreator: 'Only the person who created the poll can close it.',
    errorGone: 'This poll no longer exists.',
    errorVote: 'Your vote is not valid for this poll.',
    votedOne: '1 person voted',
    noVotesYet: 'No votes yet',
    closesAt: 'Closes {when}',
    closedAt: 'Closed {when}',
    hiddenAfterVoting: 'Results show once you vote.',
    hiddenAfterClosing: 'Results show when the poll closes.',
    withdraw: 'Withdraw my vote',
    closePoll: 'Close the poll',
    closeTitle: 'Close the poll?',
    closeBody: 'Nobody can vote or change a vote after this. The results stay.',
    closeBodyAnonymous:
      'Nobody can vote or change a vote after this. The results stay; who voted for what is deleted.',
    closeConfirm: 'Close the poll',
    choicesSingle: 'Choose one option',
    choicesMultiple: 'Choose one or more options',
    optionResult: '{percent}%, {count} votes',
    optionResultHidden: 'Results not visible yet',
    changed: 'The poll results changed.',
    loading: 'Loading the poll…',
    loadFailed: 'The poll could not be loaded.',
    retry: 'Try again',
    showVoters: 'Who voted',
    hideVoters: 'Hide voters',
    votersOf: 'Voters for {option}',
    votersEmpty: 'Nobody voted for this option.',
    votersMore: 'Show more',
    you: 'You',
    closedNotice: 'The poll is closed.',
    withdrawn: 'Your vote was withdrawn.',
  },
  tr: {
    createTitle: 'Anket oluştur',
    question: 'Soru',
    options: 'Seçenekler',
    addOption: '+ Seçenek ekle (en fazla 10)',
    multiple: 'Birden fazla seçim',
    multipleHint: 'Kişi birden çok seçeneği işaretleyebilir',
    anonymous: 'Anonim oylama',
    anonymousHint: 'Kimin neye oy verdiği kimseye, sana da gösterilmez',
    results: 'Sonuçlar',
    resultsHint: 'Oy vermeden önce sonuçlar görünsün mü?',
    resultsAfterVoting: 'Oy verince görünsün',
    ends: 'Bitiş',
    endsTomorrow: 'Yarın 17:00',
    cancel: 'Vazgeç',
    submit: 'Gönder',
    tagAnonymous: 'Anonim',
    tagClosed: 'Sonuçlandı',
    votedMany: '{count} kişi oy verdi',
    menuLabel: 'Mesaja ekle',
    menuCreate: 'Anket',
    questionPlaceholder: 'Ne sormak istiyorsun?',
    optionLabel: 'Seçenek {number}',
    optionPlaceholder: 'Seçenek {number}',
    removeOption: '{number}. seçeneği kaldır',
    moveUp: '{number}. seçeneği yukarı taşı',
    moveDown: '{number}. seçeneği aşağı taşı',
    moved: 'Seçenek {position}. sıraya taşındı ({count} seçenek).',
    resultsAlways: 'Hemen görünsün',
    resultsAfterClosing: 'Anket kapanınca görünsün',
    endsNone: 'Bitiş yok (30 gün sonra kapanır)',
    endsHour: '1 saat sonra',
    endsWeek: '1 hafta sonra',
    endsCustom: 'Özel zaman…',
    endsCustomLabel: 'Bitiş zamanı',
    endsHint: 'Şu andan 5 dakika ile 90 gün arası, senin saatinle.',
    errorQuestion: 'Bir soru yaz.',
    errorQuestionLong: 'Soru en fazla 300 karakter olabilir.',
    errorOptionsFew: 'En az 2 seçenek yaz.',
    errorOptionLong: 'Bir seçenek en fazla 100 karakter olabilir.',
    errorOptionDuplicate: 'İki seçenek aynı.',
    errorEndsInvalid: 'Bir tarih ve saat gir.',
    errorEndsSoon: 'Şu andan en az 5 dakika sonrasını seç.',
    errorEndsReason: 'Geçerli bir bitiş zamanı seç.',
    errorEndsFar: 'Önümüzdeki 90 gün içinde bir zaman seç.',
    errorThread: 'Thread içinde anket oluşturulamaz.',
    errorUnavailable: 'Anketler şu anda kullanılamıyor.',
    errorClosed: 'Bu anket kapandı.',
    errorHidden: 'Sonuçlar henüz görünmüyor.',
    errorNotCreator: 'Anketi yalnızca oluşturan kişi kapatabilir.',
    errorGone: 'Bu anket artık yok.',
    errorVote: 'Verdiğin oy bu anket için geçerli değil.',
    votedOne: '1 kişi oy verdi',
    noVotesYet: 'Henüz oy yok',
    closesAt: 'Kapanış: {when}',
    closedAt: 'Kapandı: {when}',
    hiddenAfterVoting: 'Sonuçlar oy verince görünür.',
    hiddenAfterClosing: 'Sonuçlar anket kapanınca görünür.',
    withdraw: 'Oyumu geri çek',
    closePoll: 'Anketi kapat',
    closeTitle: 'Anket kapatılsın mı?',
    closeBody: 'Bundan sonra kimse oy veremez ya da oyunu değiştiremez. Sonuçlar kalır.',
    closeBodyAnonymous:
      'Bundan sonra kimse oy veremez ya da oyunu değiştiremez. Sonuçlar kalır; kimin neye oy verdiği silinir.',
    closeConfirm: 'Anketi kapat',
    choicesSingle: 'Bir seçenek seç',
    choicesMultiple: 'Bir ya da daha fazla seçenek seç',
    optionResult: '%{percent}, {count} oy',
    optionResultHidden: 'Sonuçlar henüz görünmüyor',
    changed: 'Anket sonuçları değişti.',
    loading: 'Anket yükleniyor…',
    loadFailed: 'Anket yüklenemedi.',
    retry: 'Tekrar dene',
    showVoters: 'Kim oy verdi',
    hideVoters: 'Oy verenleri gizle',
    votersOf: '{option} için oy verenler',
    votersEmpty: 'Bu seçeneğe kimse oy vermedi.',
    votersMore: 'Daha fazla göster',
    you: 'Sen',
    closedNotice: 'Anket kapandı.',
    withdrawn: 'Verdiğin oy geri çekildi.',
  },
};
