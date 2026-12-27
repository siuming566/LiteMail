import React, { useState } from 'react'
import { ChevronDown, ChevronRight, Check, AlertCircle } from 'lucide-react'

export default function AiActivity({ steps, defaultOpen = false }) {
  const [open, setOpen] = useState(defaultOpen)
  if (!steps?.length) return null
  const okCount = steps.filter((s) => s.ok).length
  const errCount = steps.length - okCount
  return (
    <div className="ai-activity">
      <button
        type="button"
        className="ai-activity-toggle"
        aria-expanded={open}
        onClick={() => setOpen((v) => !v)}
      >
        {open ? <ChevronDown size={14} /> : <ChevronRight size={14} />}
        <span>
          {steps.length} {steps.length === 1 ? 'step' : 'steps'}
          {okCount > 0 ? ` · ${okCount} ok` : ''}
          {errCount > 0 ? ` · ${errCount} blocked/failed` : ''}
        </span>
      </button>
      {open && (
        <div className="ai-activity-list">
          {steps.map((step, idx) => (
            <details className="ai-activity-step" key={step.id || idx}>
              <summary>
                {step.ok ? (
                  <Check size={13} className="ai-step-ok" />
                ) : (
                  <AlertCircle size={13} className="ai-step-err" />
                )}
                <span>{step.summary || step.tool}</span>
              </summary>
              {step.detail && <pre>{step.detail}</pre>}
            </details>
          ))}
        </div>
      )}
    </div>
  )
}
