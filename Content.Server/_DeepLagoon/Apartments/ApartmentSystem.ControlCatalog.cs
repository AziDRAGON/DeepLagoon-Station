using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Control;
using Content.Shared._DeepLagoon.Apartments;
using Robust.Shared.ContentPack;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._DeepLagoon.Apartments;

public sealed partial class ApartmentSystem
{
    private ApartmentControlDocument? _controlCatalog;
    private string _controlCatalogDirectory = "";
    private bool _catalogEditing;
    private string CatalogPath => Path.Combine(_controlCatalogDirectory, "catalog.json");
    private void EnsureControlCatalog()
    {
        if (_controlCatalog != null) return;
        _controlCatalogDirectory = _resources.UserData.RootDir is { } root
            ? Path.Combine(root, "control-apartments") : Path.Combine(Path.GetTempPath(), "ss14-control-apartments-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_controlCatalogDirectory, "maps"));
        _resources.UserData.CreateDir(new ResPath("/control-apartments/maps"));
        _controlCatalog = ApartmentControlDocument.Load(CatalogPath);
    }
    private ApartmentControlEntry? Override(string kind, string id)
    { EnsureControlCatalog(); return _controlCatalog!.Entries.GetValueOrDefault(kind + ":" + id); }
    private bool CatalogEnabled(string kind, string id) => Override(kind, id)?.Enabled ?? true;
    private bool CatalogOwnerAllowed(string id, NetUserId owner) => Override("template", id)?.OwnerUid is not { Length: > 0 } allowed || allowed == owner.UserId.ToString();
    private string CatalogText(string text) => Loc.TryGetString(text, out var translated) ? translated : text;

    private ApartmentFurniturePrototype? EffectiveFurniture(string id)
    {
        _prototypes.TryIndex<ApartmentFurniturePrototype>(id, out var original);
        if (Override("furniture", id) is not { } entry) return original;
        return new ApartmentFurniturePrototype { ID = id, Name = entry.Name, Entity = entry.Entity, Price = entry.Price,
            Category = entry.Category, Size = new(entry.Width, entry.Height), MaxCount = entry.MaxCount,
            Product = entry.Product, Layer = entry.Layer, BlocksMovement = entry.BlocksMovement,
            AllowsOverlap = entry.AllowsOverlap, CanRotate = entry.CanRotate,
            ExistingOnly = original?.ExistingOnly ?? false, LegacyFree = original?.LegacyFree ?? false };
    }
    private IEnumerable<ApartmentFurniturePrototype> EffectiveFurniture()
    {
        EnsureControlCatalog();
        return _prototypes.EnumeratePrototypes<ApartmentFurniturePrototype>().Select(p => p.ID)
            .Concat(_controlCatalog!.Entries.Values.Where(e => e.Kind == "furniture").Select(e => e.Id)).Distinct().Select(id => EffectiveFurniture(id)!);
    }
    private ApartmentItemPrototype? EffectiveItem(string id)
    {
        if (Override("item", id) is { } e) return new() { ID = id, Entity = e.Entity, Price = e.Price, Category = e.Category };
        return _prototypes.TryIndex<ApartmentItemPrototype>(id, out var original) ? original : null;
    }
    private IEnumerable<ApartmentItemPrototype> EffectiveItems()
    {
        EnsureControlCatalog();
        return _prototypes.EnumeratePrototypes<ApartmentItemPrototype>().Select(p => p.ID)
            .Concat(_controlCatalog!.Entries.Values.Where(e => e.Kind == "item").Select(e => e.Id)).Distinct().Select(id => EffectiveItem(id)!);
    }
    private bool TryTemplate(string id, out ApartmentTemplatePrototype template)
    {
        _prototypes.TryIndex(id, out ApartmentTemplatePrototype? original);
        if (Override("template", id) is not { } e) { template = original!; return original != null; }
        template = new() { ID = id, Name = e.Name, Description = e.Description, Category = e.Category, Price = e.Price,
            Available = original?.Available ?? true, ExistingOnly = original?.ExistingOnly ?? false, GrantOnly = e.GrantOnly,
            Map = e.Map, Width = e.Width, Height = e.Height, Arrival = new(e.ArrivalX, e.ArrivalY),
            Version = original?.Version ?? 1, MaxVisitors = original?.MaxVisitors ?? 4,
            MaxFurniture = original?.MaxFurniture ?? ApartmentLayout.SafetyLimit, Floor = original?.Floor ?? "FloorWood",
            Wall = original?.Wall ?? "WallSolid", ReservedCells = original?.ReservedCells ?? new(), Furniture = original?.Furniture ?? new() };
        return true;
    }
    private ApartmentTemplatePrototype Template(string id) => TryTemplate(id, out var template) ? template : throw new InvalidOperationException("Шаблон квартиры не найден: " + id);
    private IEnumerable<ApartmentTemplatePrototype> EffectiveTemplates()
    {
        EnsureControlCatalog();
        return _prototypes.EnumeratePrototypes<ApartmentTemplatePrototype>().Select(p => p.ID)
            .Concat(_controlCatalog!.Entries.Values.Where(e => e.Kind == "template").Select(e => e.Id)).Distinct().Select(Template);
    }
    private ApartmentLiveCatalog LiveCatalog(ApartmentTemplatePrototype template) => new()
    {
        Template = new() { Id = template.ID, Name = CatalogText(template.Name), Width = template.Width, Height = template.Height,
            Version = template.Version, HasMap = template.Map != null, Floor = template.Floor, Wall = template.Wall,
            MaxFurniture = template.MaxFurniture, MaxVisitors = template.MaxVisitors, ArrivalX = template.Arrival.X, ArrivalY = template.Arrival.Y,
            ReservedCells = template.ReservedCells.ToList(), Furniture = template.Furniture.Select(p => p.Copy()).ToList() },
        Furniture = EffectiveFurniture().Select(p => new ApartmentLiveFurniture { Id = p.ID, Name = CatalogText(p.Name), Entity = p.Entity.Id,
            Category = p.Category, Price = p.Price, Product = p.Product, MaxCount = p.MaxCount, Width = p.Size.X, Height = p.Size.Y,
            Layer = p.Layer, BlocksMovement = p.BlocksMovement, AllowsOverlap = p.AllowsOverlap, CanRotate = p.CanRotate,
            LegacyFree = p.LegacyFree, ExistingOnly = p.ExistingOnly }).ToList()
    };
    private List<ApartmentControlEntry> ControlEntries()
    {
        var result = EffectiveItems().Select(p => new ApartmentControlEntry { Kind = "item", Id = p.ID, Entity = p.Entity.Id,
            Name = _prototypes.Index(p.Entity).Name, Price = p.Price, Category = p.Category, Enabled = CatalogEnabled("item", p.ID),
            Builtin = _prototypes.HasIndex<ApartmentItemPrototype>(p.ID) }).ToList();
        result.AddRange(EffectiveFurniture().Select(p => new ApartmentControlEntry { Kind = "furniture", Id = p.ID, Entity = p.Entity.Id,
            Name = CatalogText(p.Name), Price = (Catalog(p.StockKey) ?? p).Price, Category = p.Category, Enabled = CatalogEnabled("furniture", p.StockKey),
            Width = p.Size.X, Height = p.Size.Y, MaxCount = p.MaxCount, Product = p.Product, Layer = p.Layer,
            BlocksMovement = p.BlocksMovement, AllowsOverlap = p.AllowsOverlap, CanRotate = p.CanRotate,
            Builtin = _prototypes.HasIndex<ApartmentFurniturePrototype>(p.ID) }));
        result.AddRange(EffectiveTemplates().Select(p => new ApartmentControlEntry { Kind = "template", Id = p.ID,
            Name = CatalogText(p.Name), Description = CatalogText(p.Description), Price = p.Price, Category = p.Category,
            Enabled = CatalogEnabled("template", p.ID), GrantOnly = p.GrantOnly, Width = p.Width, Height = p.Height, Map = p.Map ?? "",
            ArrivalX = p.Arrival.X, ArrivalY = p.Arrival.Y, OwnerUid = Override("template", p.ID)?.OwnerUid ?? "",
            Builtin = _prototypes.HasIndex<ApartmentTemplatePrototype>(p.ID) }));
        return result;
    }

    public async Task<object> ControlCatalog(JsonElement payload)
    {
        EnsureControlCatalog();
        var request = payload.Deserialize<ApartmentControlRequest>(ControlApiSystem.Json) ?? throw new ArgumentException("Некорректный запрос каталога");
        if (request.Search.Length > 120 || request.Page is < 0 or > 10000) throw new ArgumentException("Некорректный поиск");
        if (request.Action == "search")
        {
            var matches = _prototypes.EnumeratePrototypes<EntityPrototype>().Where(p => !p.Abstract &&
                (p.ID.Contains(request.Search, StringComparison.OrdinalIgnoreCase) || p.Name.Contains(request.Search, StringComparison.OrdinalIgnoreCase) || p.Description.Contains(request.Search, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p.ID).Skip(request.Page * 50).Take(51).Select(p => new { id = p.ID, name = p.Name, description = p.Description }).ToArray();
            return new { rows = matches.Take(50).ToArray(), more = matches.Length > 50 };
        }
        if (request.Action == "list")
        {
            var rows = ControlEntries().Where(e => e.Kind == request.Kind &&
                (e.Id.Contains(request.Search, StringComparison.OrdinalIgnoreCase) || e.Name.Contains(request.Search, StringComparison.OrdinalIgnoreCase) ||
                 e.Entity.Contains(request.Search, StringComparison.OrdinalIgnoreCase) || e.Category.Contains(request.Search, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => e.Id).Skip(request.Page * 100).Take(101).ToArray();
            // Serialize explicitly: IStatusHost's normal JSON options do not define our snake_case API.
            return JsonSerializer.SerializeToElement(new { rows = rows.Take(100).ToArray(), more = rows.Length > 100,
                revision = _controlCatalog!.Revision, history = _controlCatalog.History.TakeLast(50).Reverse().ToArray() }, ControlApiSystem.Json);
        }
        if (!request.Confirmed || request.Operation == Guid.Empty || request.Reason.Trim().Length is < 3 or > 500 || request.ActorName.Length > 100)
            throw new ArgumentException("Подтвердите изменение и укажите причину");
        if (_catalogEditing || _shopping.Count > 0 || _furnitureBusy.Count > 0 || _applyTasks.Values.Any(t => !t.IsCompleted))
            throw new InvalidOperationException("Выполняется покупка или сохранение квартиры; повторите позже");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, ControlApiSystem.Json)));
        var previous = _controlCatalog!.History.FirstOrDefault(e => e.Operation == request.Operation.ToString());
        if (previous != null && previous.Hash != hash) throw new InvalidOperationException("ID операции уже использован для другого изменения");
        if (previous == null && request.ExpectedRevision != _controlCatalog.Revision) throw new InvalidOperationException("Каталог изменился; обновите список");
        _catalogEditing = true;
        try
        {
            if (previous == null)
            {
                var next = _controlCatalog.Copy();
                var audit = new ApartmentControlAudit { Operation = request.Operation.ToString(), Hash = hash, Actor = request.ActorName,
                    Reason = request.Reason.Trim(), Time = DateTime.UtcNow.ToString("O"), GrantOwner = request.OwnerUid };
                if (request.Action == "save")
                {
                    var entry = request.Entry ?? throw new ArgumentException("Выберите позицию каталога");
                    if (entry.Kind is not ("item" or "furniture" or "template") || !Regex.IsMatch(entry.Id, "^[A-Za-z0-9_.-]{1,128}$") ||
                        entry.Name.Trim().Length is < 1 or > 200 || entry.Category.Length is < 1 or > 100 || entry.Description.Length > 2000)
                        throw new ArgumentException("Некорректные поля позиции каталога");
                    if (entry.Price < (entry.Kind == "template" ? 0 : 1) || entry.Price > (entry.Kind == "template" ? 1_000_000 : 500))
                        throw new ArgumentException("Цена товара/мебели: 1–500 LC; квартиры: 0–1000000 LC");
                    var old = ControlEntries().FirstOrDefault(e => e.Kind == entry.Kind && e.Id == entry.Id);
                    if (old is { Product.Length: > 0 } && old.Product != old.Id)
                        throw new ArgumentException("Это вариант набора; изменяйте основную позицию " + old.Product);
                    if (old != null && (old.Entity != entry.Entity || old.OwnerUid != entry.OwnerUid ||
                        old.Width != entry.Width || old.Height != entry.Height || old.Product != entry.Product ||
                        old.Layer != entry.Layer || old.MaxCount != entry.MaxCount || old.Map != entry.Map))
                        throw new ArgumentException("Модель, геометрию, владельца и карту существующей позиции менять нельзя; создайте новый ID");
                    if (entry.Kind != "template")
                    {
                        if (!_prototypes.TryIndex<EntityPrototype>(entry.Entity, out var entity) || entity.Abstract)
                            throw new ArgumentException("Выберите существующий игровой прототип");
                        if (entry.Width is < 1 or > 16 || entry.Height is < 1 or > 16 || entry.MaxCount is < 1 or > 400)
                            throw new ArgumentException("Некорректные размеры/количество мебели");
                    }
                    else if (old == null)
                    {
                        if (entry.OwnerUid.Length > 0 && (!Guid.TryParse(entry.OwnerUid, out var owner) || owner == Guid.Empty)) throw new ArgumentException("Укажите UID владельца");
                        if (entry.OwnerUid.Length > 0) { entry.GrantOnly = true; entry.Price = 0; audit.GrantOwner = entry.OwnerUid; }
                        if (request.YamlZ.Length > 0)
                        {
                            var bytes = await Task.Run(() => ControlApiSystem.Unpack(request.YamlZ, 8_000_000));
                            var filename = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + ".yml";
                            entry.Map = "/control-apartments/maps/" + filename;
                            await Task.Run(() => { using var file = _resources.UserData.Open(new ResPath(entry.Map), FileMode.Create, FileAccess.Write, FileShare.Read); file.Write(bytes); file.Flush(); });
                        }
                        else if (TryTemplate(request.SourceTemplate, out var source) && source.Map != null) entry.Map = source.Map;
                        else throw new ArgumentException("Загрузите YML или выберите существующий шаблон как основу");
                        if (!ValidApartmentSize(entry.Width, entry.Height) || entry.ArrivalX < 0 || entry.ArrivalX >= entry.Width || entry.ArrivalY < 0 || entry.ArrivalY >= entry.Height)
                            throw new ArgumentException($"Квартира должна иметь размер {MinApartmentSide}–{MaxApartmentSide} тайлов по каждой оси и корректную точку прибытия");
                    }
                    audit.Before = old; audit.After = entry;
                    next.Entries[entry.Kind + ":" + entry.Id] = entry;
                    if (entry.Kind == "template" && old == null)
                    {
                        var original = _controlCatalog;
                        _controlCatalog = next;
                        try { EnsureMaps(); var validation = CreateFresh(new NetUserId(entry.OwnerUid.Length > 0 ? Guid.Parse(entry.OwnerUid) : Guid.NewGuid()), entry.Id, true); Del(validation.Grid); }
                        finally { _controlCatalog = original; }
                    }
                }
                else if (request.Action == "grant")
                {
                    if (!Guid.TryParse(request.OwnerUid, out var grantOwner) || grantOwner == Guid.Empty) throw new ArgumentException("Укажите UID получателя квартиры");
                    var entry = request.Entry ?? throw new ArgumentException("Выберите шаблон квартиры");
                    if (!TryTemplate(entry.Id, out _)) throw new ArgumentException("Шаблон не найден");
                    if (!CatalogOwnerAllowed(entry.Id, new NetUserId(grantOwner))) throw new ArgumentException("Эта квартира предназначена другому игроку");
                    audit.After = entry;
                }
                else throw new ArgumentException("Неизвестное действие каталога");
                next.Revision++;
                next.History.Add(audit);
                if (next.Entries.Count > 2000) throw new ArgumentException("Достигнут предел 2000 добавленных позиций");
                await next.Save(CatalogPath);
                _controlCatalog = next;
                previous = audit;
            }
            if (previous.GrantOwner.Length > 0 && !previous.Granted)
            {
                if (!Guid.TryParse(previous.GrantOwner, out var uid) || !CatalogOwnerAllowed(previous.After!.Id, new NetUserId(uid))) throw new ArgumentException("Недопустимый владелец квартиры");
                var (error, _) = await GrantTemplateAsync(new NetUserId(uid), previous.After!.Id);
                if (error != null) throw new InvalidOperationException("Каталог сохранён; выдача не завершена: " + error + ". Повторите тот же запрос");
                var completed = _controlCatalog.Copy();
                completed.History.First(e => e.Operation == previous.Operation).Granted = true;
                await completed.Save(CatalogPath);
                _controlCatalog = completed;
            }
        }
        finally { _catalogEditing = false; }
        foreach (var session in _players.Sessions.ToArray())
        {
            if (_shopTokens.ContainsKey(session.UserId) && CanManage(session)) PublishShop(session, "Каталог обновлён администрацией.");
            if (_editors.TryGetValue(session.UserId, out var token))
            {
                var instance = _lobbyEditors.GetValueOrDefault(session.UserId) ?? _visits.GetValueOrDefault(session.UserId)?.Apartment;
                if (instance != null)
                {
                    _commerceRequests.Remove(session.UserId);
                    RaiseNetworkEvent(new ApartmentCatalogUpdatedEvent(token, LiveCatalog(Template(instance.Template.ID))), session);
                }
            }
        }
        return new { message = "Каталог квартир обновлён без перезапуска", revision = _controlCatalog!.Revision };
    }
}
