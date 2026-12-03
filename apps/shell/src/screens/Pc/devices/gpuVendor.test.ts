/**
 * `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). The vendor helpers are
 * covered by tests/shell-e2e/pc-settings.spec.ts too; these are the ones the top bar uses, and when the «Видеокарта»
 * card shows.
 */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { describeGpuChoice, gpuShortName, pickGpuPanel, primaryGpu } from './gpuVendor.ts';

describe('primaryGpu', () => {
  const gpu = (model: string): { model: string } => ({ model });

  it('takes the discrete card over the Intel iGPU next to it, whatever the order', () => {
    const igpu = gpu('Intel(R) UHD Graphics 770');
    const rtx = gpu('NVIDIA GeForce RTX 4070');
    assert.equal(primaryGpu([igpu, rtx]), rtx);
    assert.equal(primaryGpu([rtx, igpu]), rtx);
    assert.equal(primaryGpu([igpu, gpu('AMD Radeon RX 7800 XT')])?.model, 'AMD Radeon RX 7800 XT');
  });

  it('skips virtual adapters and falls back to the first one', () => {
    const parsec = gpu('Parsec Virtual Display Adapter');
    assert.equal(primaryGpu([parsec, gpu('Intel(R) Arc(TM) A770 Graphics')])?.model, 'Intel(R) Arc(TM) A770 Graphics');
    assert.equal(primaryGpu([parsec]), parsec);
    assert.equal(primaryGpu([]), null);
  });
});

describe('gpuShortName', () => {
  it('keeps the model number players know', () => {
    assert.equal(gpuShortName('NVIDIA GeForce RTX 4070'), 'RTX 4070');
    assert.equal(gpuShortName('AMD Radeon RX 7800 XT'), 'RX 7800 XT');
    assert.equal(gpuShortName('NVIDIA GeForce GTX 1660 SUPER'), 'GTX 1660 SUPER');
    assert.equal(gpuShortName('NVIDIA GeForce RTX 4060 Ti'), 'RTX 4060 Ti');
    assert.equal(gpuShortName('AMD Radeon RX 7900 XTX'), 'RX 7900 XTX');
    assert.equal(gpuShortName('Radeon RX 580 Series'), 'RX 580');
    assert.equal(gpuShortName('NVIDIA GeForce RTX 3060 Laptop GPU'), 'RTX 3060');
    assert.equal(gpuShortName('Intel(R) Arc(TM) A770 Graphics'), 'Arc A770');
  });

  it('drops only the vendor and trademarks from a name without a model number', () => {
    assert.equal(gpuShortName('Intel(R) UHD Graphics 770'), 'UHD Graphics 770');
    assert.equal(gpuShortName('AMD Radeon(TM) Graphics'), 'Radeon Graphics');
    assert.equal(gpuShortName('Microsoft Basic Display Adapter'), 'Microsoft Basic Display Adapter');
  });
});

describe('pickGpuPanel', () => {
  const RTX = 'NVIDIA GeForce RTX 4070';
  type Vendor = 'nvidia' | 'amd' | 'intel';
  const panel = (vendor: Vendor, over: Record<string, unknown> = {}) => ({
    vendor,
    name: vendor,
    installed: true,
    found: 'registered' as const,
    players: true,
    blocked: null,
    ...over,
  });

  it('shows the NVIDIA button with the feature on even when pc_gpu_panels found nothing', () => {
    const choice = pickGpuPanel([RTX], []);
    assert.equal(choice?.vendor, 'nvidia');
    assert.equal(choice?.model, RTX);
    assert.equal(choice?.panel.installed, false);
    assert.equal(choice?.panel.name, 'NVIDIA Control Panel');
  });

  it('shows it when the install check failed or the Agent refused, so the click can say why', () => {
    for (const over of [
      { installed: false, found: null, blocked: 'notInstalled' },
      { players: false, blocked: 'noSession' },
      { players: null },
    ]) {
      assert.equal(pickGpuPanel([RTX], [panel('nvidia', over)])?.vendor, 'nvidia', JSON.stringify(over));
    }
  });

  it("offers AMD and Intel only with the owner's switch, and never a card the PC lacks", () => {
    const radeon = 'AMD Radeon RX 6600';
    assert.equal(pickGpuPanel([radeon], [panel('amd', { players: false, blocked: 'otherVendors' })]), null);
    assert.equal(pickGpuPanel([radeon], []), null);
    assert.equal(pickGpuPanel([radeon], [panel('amd', { installed: false })])?.vendor, 'amd');
    assert.equal(pickGpuPanel(['Microsoft Basic Display Adapter'], [panel('nvidia')]), null);
    assert.equal(pickGpuPanel(null, [panel('nvidia', { installed: false })]), null);
  });

  it('explains the decision in one log line', () => {
    const line = describeGpuChoice(true, [RTX], [], pickGpuPanel([RTX], []));
    assert.match(line, /^graphics panel card shown: nvidia/);
    assert.match(line, /features\.gpuPanel=true/);
    assert.match(line, /RTX 4070/);
    assert.match(describeGpuChoice(false, [RTX], null, null), /hidden: features\.gpuPanel is off/);
    assert.match(
      describeGpuChoice(true, ['Microsoft Basic Display Adapter'], [], null),
      /no NVIDIA, AMD or Intel card/,
    );
  });
});
