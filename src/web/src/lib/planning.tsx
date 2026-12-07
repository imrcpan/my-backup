import { useEffect, useRef, useState } from 'react'
import { Loader2Icon, SquareIcon } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { useI18n } from '@/lib/i18n'

/** The way to stop a plan that is being made: each plan gets a signal, and aborting it ends the request and the planning behind it. */
export function usePlanAbort() {
  const controller = useRef<AbortController | null>(null)
  return {
    /** A signal for the plan that is about to start. */
    next: (): AbortSignal => {
      controller.current = new AbortController()
      return controller.current.signal
    },
    abort: () => controller.current?.abort(),
  }
}

/** Says that a plan is being made, for how long, and lets the user stop it. */
export function PlanningStatus({ onStop }: { onStop: () => void }) {
  const { t } = useI18n()
  const [seconds, setSeconds] = useState(0)

  useEffect(() => {
    const started = Date.now()
    const timer = setInterval(() => setSeconds(Math.floor((Date.now() - started) / 1000)), 1000)
    return () => clearInterval(timer)
  }, [])

  return (
    <div className="flex flex-col gap-2 rounded-md border bg-muted/30 p-3 text-sm">
      <div className="flex items-center justify-between gap-3">
        <span className="flex items-center gap-2">
          <Loader2Icon className="size-4 animate-spin" />
          {t('planning.working', { seconds })}
        </span>
        <Button type="button" variant="outline" size="xs" onClick={onStop}>
          <SquareIcon />
          {t('planning.cancel')}
        </Button>
      </div>
      <p className="text-xs text-muted-foreground">{t('planning.hint')}</p>
    </div>
  )
}
