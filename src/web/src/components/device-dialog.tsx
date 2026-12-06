import { useEffect, useState } from 'react'
import { EyeIcon, EyeOffIcon } from 'lucide-react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { DiskPicker, diskName } from '@/components/disk-picker'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/components/ui/field'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Input } from '@/components/ui/input'
import { InputGroup, InputGroupAddon, InputGroupButton, InputGroupInput } from '@/components/ui/input-group'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select'
import { api } from '@/lib/api'
import { useI18n } from '@/lib/i18n'
import type { Disk } from '@/lib/types'
import { useNotify } from '@/lib/notify'
import type { Device, DeviceKind } from '@/lib/types'

/** Adds a device, or changes one. A built-in device keeps its id and its kind. */
export function DeviceDialog({
  open,
  onOpenChange,
  device,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  device?: Device
}) {
  const { t } = useI18n()
  const notify = useNotify()
  const queryClient = useQueryClient()
  const known = useQuery({ queryKey: ['devices'], queryFn: api.devices.list, enabled: open })
  const [id, setId] = useState('')
  const [name, setName] = useState('')
  const [kind, setKind] = useState<DeviceKind>('ExternalDisk')
  const [uuid, setUuid] = useState('')
  const [remote, setRemote] = useState('')
  const [url, setUrl] = useState('')
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [showPassword, setShowPassword] = useState(false)

  useEffect(() => {
    if (!open) return
    setId(device?.id ?? '')
    setName(device?.name ?? '')
    setKind(device?.kind ?? 'ExternalDisk')
    setUuid(device?.uuid ?? '')
    setRemote(device?.rcloneRemote ?? '')
    setUrl(device?.url ?? '')
    setUsername(device?.username ?? '')
    // The saved password is not sent to the browser; empty keeps it.
    setPassword('')
    setShowPassword(false)
  }, [open, device])

  const save = useMutation({
    mutationFn: () => {
      const input = {
        id,
        name,
        kind,
        uuid: kind === 'ExternalDisk' ? uuid : undefined,
        rcloneRemote: kind === 'Rclone' ? remote : undefined,
        url: kind === 'WebDav' ? url : undefined,
        username: kind === 'WebDav' ? username : undefined,
        password: kind === 'WebDav' ? password : undefined,
      }
      return device ? api.devices.update(device.id, input) : api.devices.create(input)
    },
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['devices'] })
      notify.success('devices.saved')
      onOpenChange(false)
    },
    onError: notify.error,
  })

  /** Choosing a disk fills in its UUID, and a name and an id if there are none yet. */
  const pickDisk = (disk: Disk) => {
    setUuid(disk.uuid)
    const name_ = diskName(disk, '')
    if (name.trim() === '' && name_ !== '') setName(name_)
    if (id.trim() === '' && device == null) {
      const slug = name_
        .toLowerCase()
        .replace(/[^a-z0-9_-]+/g, '-')
        .replace(/^[^a-z0-9]+|-+$/g, '')
        .slice(0, 32)
      if (slug !== '') setId(slug)
    }
  }

  const kinds: { value: DeviceKind; label: string }[] = [
    { value: 'ExternalDisk', label: t('devices.kind.ExternalDisk') },
    { value: 'Rclone', label: t('devices.kind.Rclone') },
    { value: 'WebDav', label: t('devices.kind.WebDav') },
  ]
  const fixedKind = device != null && (device.isBuiltIn || device.kind === 'Local')
  const items = fixedKind ? [{ value: kind, label: t(`devices.kind.${kind}`) }] : kinds

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>{device ? t('devices.edit') : t('devices.add')}</DialogTitle>
          <DialogDescription>{t('page.devices.description')}</DialogDescription>
        </DialogHeader>
        <form
          id="device-form"
          // The fields scroll when the window is too low; the title and the buttons stay in view.
          className="-mx-4 max-h-[60vh] overflow-y-auto px-4"
          onSubmit={(event) => {
            event.preventDefault()
            save.mutate()
          }}
        >
          <FieldGroup>
            <Field>
              <FieldLabel htmlFor="device-id">{t('devices.field.id')}</FieldLabel>
              <Input
                id="device-id"
                value={id}
                disabled={device != null}
                autoComplete="off"
                onChange={(event) => setId(event.target.value)}
              />
              <FieldDescription>{t('devices.field.id.hint')}</FieldDescription>
            </Field>
            <Field>
              <FieldLabel htmlFor="device-name">{t('devices.field.name')}</FieldLabel>
              <Input
                id="device-name"
                value={name}
                autoComplete="off"
                onChange={(event) => setName(event.target.value)}
              />
            </Field>
            <Field>
              <FieldLabel>{t('devices.field.kind')}</FieldLabel>
              <Select
                items={items}
                value={kind}
                disabled={fixedKind}
                onValueChange={(value) => setKind(value as DeviceKind)}
              >
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {items.map((item) => (
                    <SelectItem key={item.value} value={item.value}>
                      {item.label}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </Field>
            {kind === 'ExternalDisk' && (
              <>
                <DiskPicker uuid={uuid} onPick={pickDisk} currentDeviceId={device?.id} devices={known.data ?? []} />
                <Field>
                  <FieldLabel htmlFor="device-uuid">{t('devices.field.uuid')}</FieldLabel>
                  <Input
                    id="device-uuid"
                    value={uuid}
                    autoComplete="off"
                    placeholder="1234-ABCD"
                    onChange={(event) => setUuid(event.target.value)}
                  />
                  <FieldDescription>{t('devices.field.uuid.hint')}</FieldDescription>
                </Field>
              </>
            )}
            {kind === 'Rclone' && (
              <Field>
                <FieldLabel htmlFor="device-remote">{t('devices.field.remote')}</FieldLabel>
                <Input
                  id="device-remote"
                  value={remote}
                  autoComplete="off"
                  placeholder="gdrive"
                  onChange={(event) => setRemote(event.target.value)}
                />
                <FieldDescription>{t('devices.field.remote.hint')}</FieldDescription>
              </Field>
            )}
            {kind === 'WebDav' && (
              <>
                <Field>
                  <FieldLabel htmlFor="device-url">{t('devices.field.url')}</FieldLabel>
                  <Input
                    id="device-url"
                    value={url}
                    autoComplete="off"
                    placeholder="https://example.com/remote.php/dav/files/me"
                    onChange={(event) => setUrl(event.target.value)}
                  />
                  <FieldDescription>{t('devices.field.url.hint')}</FieldDescription>
                  {/^http:\/\//i.test(url.trim()) && (
                    <Alert variant="destructive">
                      <AlertDescription>{t('devices.field.url.insecure')}</AlertDescription>
                    </Alert>
                  )}
                </Field>
                <Field>
                  <FieldLabel htmlFor="device-username">{t('devices.field.username')}</FieldLabel>
                  <Input
                    id="device-username"
                    value={username}
                    autoComplete="off"
                    onChange={(event) => setUsername(event.target.value)}
                  />
                </Field>
                <Field>
                  <FieldLabel htmlFor="device-password">{t('devices.field.password')}</FieldLabel>
                  <InputGroup>
                    <InputGroupInput
                      id="device-password"
                      type={showPassword ? 'text' : 'password'}
                      value={password}
                      autoComplete="new-password"
                      placeholder={device?.hasPassword ? t('devices.field.password.keep') : undefined}
                      onChange={(event) => setPassword(event.target.value)}
                    />
                    <InputGroupAddon align="inline-end">
                      <InputGroupButton
                        aria-label={showPassword ? t('object.password.hide') : t('object.password.show')}
                        onClick={() => setShowPassword(!showPassword)}
                      >
                        {showPassword ? <EyeOffIcon /> : <EyeIcon />}
                      </InputGroupButton>
                    </InputGroupAddon>
                  </InputGroup>
                  <FieldDescription>{t('devices.field.password.hint')}</FieldDescription>
                </Field>
              </>
            )}
          </FieldGroup>
        </form>
        <DialogFooter>
          <Button variant="outline" onClick={() => onOpenChange(false)}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" form="device-form" disabled={save.isPending}>
            {t('common.save')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
