import React from 'react'
import {
  Bold,
  Italic,
  Underline,
  Strikethrough,
  List,
  ListOrdered,
  AlignLeft,
  AlignCenter,
  AlignRight,
  Undo2,
  Redo2,
} from 'lucide-react'
const groups = [
  [
    ['Bold', Bold],
    ['Italic', Italic],
    ['Underline', Underline],
    ['StrikeThrough', Strikethrough],
    ['ForeColor', null, '#c00000'],
    ['HiliteColor', null, '#fff099'],
  ],
  [
    ['InsertUnorderedList', List],
    ['InsertOrderedList', ListOrdered],
    ['JustifyLeft', AlignLeft],
    ['JustifyCenter', AlignCenter],
    ['JustifyRight', AlignRight],
  ],
  [
    ['Undo', Undo2],
    ['Redo', Redo2],
  ],
]
const titles = {
  StrikeThrough: 'Strikethrough',
  ForeColor: 'Red text',
  HiliteColor: 'Yellow highlight',
  InsertUnorderedList: 'Bullets',
  InsertOrderedList: 'Numbering',
  JustifyLeft: 'Align left',
  JustifyCenter: 'Centre',
  JustifyRight: 'Align right',
}
export default function Format({ run }) {
  return (
    <div className="format">
      <select
        aria-label="Font"
        onChange={(e) => run('fontName', e.target.value)}
      >
        {[
          'Segoe UI',
          'Calibri',
          'Arial',
          'Georgia',
          'Verdana',
          'Times New Roman',
        ].map((name) => (
          <option key={name}>{name}</option>
        ))}
      </select>
      <select
        aria-label="Font size"
        defaultValue="3"
        onChange={(e) => run('fontSize', e.target.value)}
      >
        {[8, 10, 11, 14, 18, 24, 36].map((size, i) => (
          <option key={size} value={i + 1}>
            {size}
          </option>
        ))}
      </select>
      {groups.map((group) => (
        <div className="group-tools" key={group[0][0]}>
          {group.map(([cmd, Icon, arg]) => (
            <button
              key={cmd}
              title={titles[cmd] || cmd}
              className={cmd}
              onMouseDown={(e) => e.preventDefault()}
              onClick={() => run(cmd, arg)}
            >
              {Icon ? <Icon /> : cmd === 'ForeColor' ? 'A' : 'ab'}
            </button>
          ))}
        </div>
      ))}
    </div>
  )
}
