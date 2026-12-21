import { memo, useDeferredValue, useMemo, useRef, useState } from 'react';
import { useBackend } from '../../backend';
import { Tooltip } from '../../components/Tooltip';
import { TintedSprite } from '../../components/PlayerTheme';
import { rank } from '../fuzzySearch';
import { type IconLayer, useIcon } from '../tguiIcons';
import { CabinetWear } from './CabinetWear';
import { BrandDisplay } from './BrandDisplay';
import { ProductShelves } from './ProductShelves';
import './VendingMachine.scss';

type Item = {
  key: string;
  id: string;
  type: number;
  name: string;
  description: string;
  code: string;
  price: number;
  pricePending?: boolean;
  priceText: string;
  currency: string;
  category?: number;
  layers?: IconLayer[];
};
type Stock = { key: string; available: boolean; unlimited: boolean; amount: string };
type Data = {
  title?: string;
  items?: Item[];
  categories?: { id: number; name: string }[];
  stock?: Stock[];
  labels?: Record<string, string>;
  hasBankAccount?: boolean;
  balanceText?: string;
  acceptsCash?: boolean;
  cashText?: string;
  requiresCash?: boolean;
  status?: 'ready' | 'off' | 'broken' | 'busy' | 'denied';
};
const NO_ITEMS: Item[] = [];
const NO_LABELS: Record<string, string> = {};

/** Shelves already mount only nearby products, including one row for preloading icons. */
const ProductSprite = memo(({ item, large = false, noImage }: { item: Item; large?: boolean; noImage: string }) => {
  const lazyLayers = useIcon(item.layers ? '' : item.id);
  const layers = item.layers ?? lazyLayers;
  return (
    <span className={`VendingMachine__sprite${large ? ' VendingMachine__sprite--large' : ''}`} aria-hidden="true">
      {layers.length ? <>
        {!large && <span className="VendingMachine__sprite-extrusion">{layers.map((layer, index) => layer.color.toLowerCase() === '#ffffff' ? (
          <img key={index} src={layer.url} alt="" draggable={false} />
        ) : <TintedSprite key={index} image={layer.url} color={layer.color} />)}</span>}
        <span className="VendingMachine__sprite-face">{layers.map((layer, index) => layer.color.toLowerCase() === '#ffffff' ? (
          <img key={index} src={layer.url} alt="" draggable={false} />
        ) : (
          <TintedSprite key={index} image={layer.url} color={layer.color} />
        ))}</span>
        {!large && layers.map((layer, index) => <span key={index} className="VendingMachine__sprite-shine" style={{ maskImage: `url("${layer.url}")` }} />)}
      </> : <span className="VendingMachine__no-image">{noImage}</span>}
    </span>
  );
});

const quantity = (labels: Record<string, string>, entry?: Stock) => !entry?.available ? labels.unavailable
  : entry.unlimited ? labels.unlimited : `${labels.remaining}: ${entry.amount}`;

const ProductCard = memo(({ item, entry, selected, labels, onSelect }: {
  item: Item;
  entry?: Stock;
  selected: boolean;
  labels: Record<string, string>;
  onSelect: (key: string) => void;
}) => {
  const available = entry?.available === true;
  const remaining = quantity(labels, entry);
  return <Tooltip content={<div className="VendingMachine__tip"><strong>{item.name}</strong><p>{item.description}</p><span>{item.priceText} · {remaining}</span></div>}>
    <button type="button" className={`VendingMachine__product${selected ? ' is-selected' : ''}${available ? '' : ' is-empty'}`}
      aria-label={`${item.code}. ${item.name}. ${item.priceText}. ${remaining}`}
      aria-pressed={selected} onClick={() => onSelect(item.key)}>
      <span className="VendingMachine__quantity">{!available ? '—' : entry.unlimited ? '∞' : `×${entry.amount}`}</span>
      <span className="VendingMachine__well" aria-hidden="true">
        <span className="VendingMachine__niche-back" />
        <span className="VendingMachine__niche-wall is-left" /><span className="VendingMachine__niche-wall is-right" />
        <span className="VendingMachine__niche-floor"><span className="VendingMachine__floor-light" /></span>
        <span className="VendingMachine__niche-lamp" /><span className="VendingMachine__light-beam" />
        <span className="VendingMachine__contact-shadow" />
        <ProductSprite item={item} noImage={labels['no-image']} />
      </span>
      <span className="VendingMachine__ticket"><span>{item.code}</span><span>{item.priceText}</span></span>
    </button>
  </Tooltip>;
});

export const VendingMachine = () => {
  const { config } = useBackend<Data>();
  return <Storefront key={config.presentation} />;
};

const Storefront = () => {
  const { config: { presentation }, data, act } = useBackend<Data>();
  const labels = data.labels ?? NO_LABELS;
  const t = (key: string) => labels[key] ?? '';
  const items = data.items ?? NO_ITEMS;
  const stock = useMemo(() => new Map((data.stock ?? []).map(entry => [entry.key, entry])), [data.stock]);
  const [query, setQuery] = useState('');
  const [previewKey, setPreviewKey] = useState<string | null>(null);
  const [selectedCategory, setSelectedCategory] = useState<number>();
  const categories = data.categories;
  const activeCategory = categories?.find(category => category.id === selectedCategory)?.id ?? categories?.[0]?.id;
  if (selectedCategory !== activeCategory) {
    setSelectedCategory(activeCategory);
    setPreviewKey(null);
  }
  const deferredQuery = useDeferredValue(query);
  // Match the native vending search, including typos, word order and ё/е normalization.
  const filtered = useMemo(() => rank(items, deferredQuery, item => `${item.name} ${item.code} ${item.priceText}`), [items, deferredQuery]);
  const visible = useMemo(() => activeCategory === undefined ? filtered : filtered.filter(item => item.category === activeCategory), [activeCategory, filtered]);
  const preview = items.find(item => item.key === previewKey && (activeCategory === undefined || item.category === activeCategory));
  const currentStock = preview ? stock.get(preview.key) : undefined;
  const isUnavailable = !currentStock?.available;
  const blocked = data.status === 'off' || data.status === 'broken' || data.status === 'busy';
  const status = data.status && data.status !== 'ready' ? t(data.status) : '';
  const cabinet = useRef<HTMLDivElement>(null);

  if (!data.items || !data.labels) return <div className="VendingMachine" aria-busy="true" />;

  return (
    <div className={`VendingMachine${categories?.length ? ' VendingMachine--categorized' : ''}`} ref={cabinet} onDragStart={event => event.preventDefault()}>
      <CabinetWear surface={cabinet} />
      <div className="VendingMachine__frame" aria-hidden="true">
        <span className="VendingMachine__screw is-top-left" /><span className="VendingMachine__screw is-top-right" />
        <span className="VendingMachine__screw is-bottom-left" /><span className="VendingMachine__screw is-bottom-right" />
        <span className="VendingMachine__hinge is-upper" /><span className="VendingMachine__hinge is-lower" />
      </div>
      <header className="VendingMachine__brand" data-wear-protect="box">
        <BrandDisplay title={data.title ?? ''} powered={data.status !== 'off' && data.status !== 'broken'} />
      </header>
      {!!categories?.length && <div className="VendingMachine__categories" role="group" aria-label={t('categories')}>
        {categories.map(({ id, name }) => <button key={id} type="button" data-wear-protect="box"
          aria-pressed={id === activeCategory} onClick={() => {
            if (id === activeCategory) return;
            setSelectedCategory(id);
            setPreviewKey(null);
          }}>
          {deferredQuery ? `${name} (${filtered.filter(item => item.category === id).length})` : name}
        </button>)}
      </div>}
      <div className="VendingMachine__toolbar">
        <input type="search" value={query} placeholder={t('search')} aria-label={t('search')} data-wear-protect="box" onChange={event => setQuery(event.target.value)} />
        <span className="VendingMachine__count" data-wear-protect="box">{filtered.length} / {items.length}</span>
      </div>
      <main className="VendingMachine__body">
        <section className="VendingMachine__glass" data-wear-protect="box" aria-label={t('catalogue')}>
          <ProductShelves items={visible} resetKey={`${activeCategory ?? ''}:${deferredQuery}`}
            empty={<p className="VendingMachine__empty" role="status">{t(items.length ? 'no-results' : 'empty')}</p>}
            renderItem={item => <ProductCard key={item.key} item={item} entry={stock.get(item.key)}
              selected={previewKey === item.key} labels={labels} onSelect={setPreviewKey} />} />
        </section>
        <aside className="VendingMachine__side" data-wear-protect="box" aria-label={t('preview')}>
          <div className="VendingMachine__display">
            <span className="VendingMachine__caption">{t('balance')}</span>
            <strong className="VendingMachine__balance">{data.hasBankAccount ? data.balanceText : t('no-account')}</strong>
            {data.acceptsCash && <div className="VendingMachine__cash"><span>{t('cash')}</span><span>{data.cashText}</span></div>}
            {!data.requiresCash && <div className="VendingMachine__free">{t('free')}</div>}
          </div>
          <div className="VendingMachine__details">
            {preview ? <>
              <span className="VendingMachine__caption">{t('preview')} · {preview.code}</span>
              <h2>{preview.name}</h2>
              <div className="VendingMachine__details-body">
                <div className="VendingMachine__hero"><ProductSprite item={preview} large noImage={t('no-image')} /></div>
                <p className="VendingMachine__description">{preview.description}</p>
              </div>
              <div className="VendingMachine__price"><strong>{preview.priceText}</strong><span>{quantity(labels, currentStock)}</span></div>
              <button type="button" className="VendingMachine__buy" disabled={isUnavailable || blocked || preview.pricePending}
                onClick={() => act('vend', { id: preview.id, type: preview.type, price: preview.price, currency: preview.currency, presentation })}>
                {isUnavailable ? t('unavailable') : `${t('buy')} · ${preview.priceText}`}
              </button>
            </> : <p className="VendingMachine__empty">{t('select')}</p>}
          </div>
          <div className={`VendingMachine__status${data.status === 'denied' ? ' is-denied' : ''}`} role="status" aria-live="polite">{status}</div>
        </aside>
      </main>
      <footer className="VendingMachine__footer"><div className="VendingMachine__chute" data-wear-protect="box">{t('chute')}</div><span data-wear-protect="text">{preview?.currency === 'LC' ? t('payment-lc') : data.requiresCash ? t('payment') : t('free')}</span></footer>
    </div>
  );
};
