export const accounts = [
  'Gmail Personal',
  'Gmail Business',
  'Yahoo Mail',
  'iCloud Mail',
  'IMAP Account',
]
export const folders = ['Inbox', 'Sent', 'Drafts', 'Archive', 'Trash']
export const address = (i) =>
  'taylor.' + ['personal', 'work', 'yahoo', 'icloud', 'imap'][i] + '@example.test'

const today = [
  [
    'Chris',
    'Project update',
    '10:42',
    0,
    'Hi Taylor,\n\nPlease find the latest project update attached.\n\nEverything is progressing as planned.\nLet me know if you have any questions.\n\nBest regards,\nChris',
  ],
  [
    'GitHub',
    'Build completed successfully',
    '10:15',
    1,
    'The latest build of LiteMail passed all 48 checks. The preview is ready for review.',
  ],
  [
    'James',
    'Re: Meeting notes',
    '09:38',
    1,
    'Thanks for the notes, Taylor. I will circulate the revised timeline on Friday.',
  ],
  [
    'Amazon',
    'Your order has been dispatched',
    '09:12',
    2,
    'Your desk lamp is on its way. Delivery is expected tomorrow between 10 am and noon.',
  ],
  [
    'Sarah',
    'Christmas arrangements',
    '08:56',
    3,
    'Hi Taylor,\n\nDinner starts at six. Could you bring the board games?\n\nSarah',
  ],
  [
    'Support',
    'Account notification',
    '08:30',
    4,
    'Your account preferences have been updated. Weekly reports are now enabled.',
  ],
]
const earlier = [
  [
    'Olivia',
    'Weekend walk',
    0,
    'Shall we meet at the north gate on Saturday at nine?',
  ],
  [
    'Library',
    'Reservation available',
    0,
    'Your reserved book is ready for collection at the main desk.',
  ],
  [
    'Alex',
    'Photos from the trip',
    0,
    'I found the harbour photos. Shall I print a copy for you?',
  ],
  [
    'Newsletter',
    'This week in design',
    0,
    'Join our typography workshop on Thursday at noon.',
  ],
  [
    'Finance',
    'Travel receipts',
    1,
    'Please submit your receipts before the end of the month.',
  ],
  [
    'Sam',
    'Lunch on Friday',
    2,
    'The new noodle shop is open. Are you free at twelve?',
  ],
  [
    'Studio',
    'Class reminder',
    2,
    'Your pottery class starts at seven. Please bring an apron.',
  ],
  ['Lee', 'Tickets confirmed', 3, 'We have seats in row C for the matinee.'],
  [
    'Jo',
    'Garden plans',
    4,
    'The seedlings arrive on Tuesday. Can you help with planting?',
  ],
  [
    'Team',
    'Maintenance window',
    4,
    'The shared drive will be offline on Sunday morning.',
  ],
]
export function sample() {
  const rows = [
    ...today,
    ...earlier.map(([name, subject, account, body], i) => [
      name,
      subject,
      '0' + (9 - (i % 8)) + ':15',
      account,
      body,
    ]),
  ]
  const messages = rows.map(([name, subject, time, account, body], i) => {
    const date = new Date()
    date.setDate(date.getDate() - Math.floor(i / 6))
    date.setHours(...time.split(':').map(Number), 0, 0)
    return {
      id: String(i),
      name,
      subject,
      account,
      body,
      date: +date,
      folder: 'Inbox',
      from: name.toLowerCase() + '@example.test',
      to: address(account),
      unread: i < 2 || i >= 6,
      flagged: i === 4,
      files: [],
    }
  })
  messages[2].cc = 'alex@example.test'
  messages[0].files = [report()]
  return { messages, custom: accounts.map(() => []) }
}

// A small, self-contained ASCII PDF with byte offsets for the cross-reference table.
function report() {
  const stream =
    'BT /F1 22 Tf 60 730 Td (Project report) Tj /F1 13 Tf 0 -42 Td (Status: On schedule) Tj 0 -24 Td (Next step: Review the prototype with the team on Friday.) Tj ET'
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>',
    '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
    '<< /Length ' + stream.length + ' >>\nstream\n' + stream + '\nendstream',
  ]
  let pdf = '%PDF-1.4\n',
    xref = 'xref\n0 6\n0000000000 65535 f \n'
  objects.forEach((obj, i) => {
    xref += String(pdf.length).padStart(10, '0') + ' 00000 n \n'
    pdf += i + 1 + ' 0 obj\n' + obj + '\nendobj\n'
  })
  pdf +=
    xref +
    'trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n' +
    pdf.length +
    '\n%%EOF'
  return new File([pdf], 'Project report.pdf', { type: 'application/pdf' })
}
