import { ChangeEvent, DragEvent, ReactNode, useMemo, useState } from "react";

type FormField = {
  fieldName: string;
  label: string;
};

type FormComponent = {
  id: string;
  type: string;
  label: string;
  ignored: boolean;
  fields: FormField[];
};

type FormScreen = {
  id: string;
  type: string;
  header: string;
  components: FormComponent[];
};

type XsdNode = {
  name: string;
  kind: string;
  type?: string;
  minOccurs?: string;
  maxOccurs?: string;
  restrictions?: string;
  children: XsdNode[];
};

type MappingItem = {
  formId: string;
  formLabel: string;
  formType: string;
  xsdPath?: string;
  processed: boolean;
};

type ServiceField = {
  name: string;
  value: string;
};

type VmDocumentSettings = {
  rootElement: string;
  namespace?: string;
  prefix: string;
  rootAttributes: ServiceField[];
};

type VmParam = {
  id: string;
  name: string;
  value: string;
  condition?: string;
  description?: string;
  processed: boolean;
};

type VmParamSet = {
  id: string;
  name: string;
  value: string;
  params: VmParam[];
  condition?: string;
  loop?: string;
  innerLoop?: string;
  processed?: boolean;
};

type AnalysisResponse = {
  form: {
    service?: string;
    serviceName?: string;
    screens: FormScreen[];
  };
  xsd: {
    nodes: XsdNode[];
  };
  mappings: MappingItem[];
  draft: {
    serviceName?: string;
    settings: VmDocumentSettings;
    serviceFields: ServiceField[];
    params: VmParam[];
    paramSets: VmParamSet[];
    blockOrder?: string[];
  };
};

type Step = "upload" | "mapping" | "builder";

type TemplateParamItem =
  | { kind: "param"; key: string; param: VmParam }
  | { kind: "group"; key: string; name: string; params: VmParam[] };

type TemplateSetItem =
  | { kind: "set"; key: string; set: VmParamSet }
  | { kind: "group"; key: string; value: string; sets: VmParamSet[] };

const API_BASE = import.meta.env.VITE_API_BASE ?? "";
const disabledScenarioOptions: Array<{ label: string; value: string }> = [];

export function App() {
  const [step, setStep] = useState<Step>("upload");
  const [jsonFile, setJsonFile] = useState<File | null>(null);
  const [xsdFile, setXsdFile] = useState<File | null>(null);
  const [analysis, setAnalysis] = useState<AnalysisResponse | null>(null);
  const [serviceFields, setServiceFields] = useState<ServiceField[]>([]);
  const [settings, setSettings] = useState<VmDocumentSettings | null>(null);
  const [params, setParams] = useState<VmParam[]>([]);
  const [paramSets, setParamSets] = useState<VmParamSet[]>([]);
  const [blockOrder, setBlockOrder] = useState<string[]>([]);
  const [draggedBlockIds, setDraggedBlockIds] = useState<string[]>([]);
  const [draggedParamIds, setDraggedParamIds] = useState<string[]>([]);
  const [copiedParams, setCopiedParams] = useState<VmParam[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>("");

  const pendingMappings = useMemo(
    () => analysis?.mappings.filter((item) => !item.processed) ?? [],
    [analysis]
  );
  const includedParams = useMemo(() => params.filter((param) => param.processed), [params]);
  const excludedParams = useMemo(() => params.filter((param) => !param.processed), [params]);
  const includedItems = useMemo(() => groupTemplateItems(includedParams), [includedParams]);
  const excludedItems = useMemo(() => groupTemplateItems(excludedParams), [excludedParams]);
  const includedParamSets = useMemo(() => paramSets.filter((set) => set.processed !== false), [paramSets]);
  const excludedParamSets = useMemo(() => paramSets.filter((set) => set.processed === false), [paramSets]);
  const excludedNestedParams = useMemo(() => paramSets.filter((set) => set.processed !== false).flatMap((set) => set.params.filter((param) => !param.processed)), [paramSets]);
  const excludedNestedItems = useMemo(() => groupTemplateItems(excludedNestedParams), [excludedNestedParams]);
  const includedSetItems = useMemo(() => groupParamSetItems(includedParamSets), [includedParamSets]);
  const excludedSetItems = useMemo(() => groupParamSetItems(excludedParamSets), [excludedParamSets]);
  const orderIndex = useMemo(() => new Map(blockOrder.map((id, index) => [id, index])), [blockOrder]);
  const orderItems = <T extends { ids: string[] },>(items: T[]) => [...items].sort((left, right) => {
    const leftIndex = Math.min(...left.ids.map((id) => orderIndex.get(id) ?? Number.MAX_SAFE_INTEGER));
    const rightIndex = Math.min(...right.ids.map((id) => orderIndex.get(id) ?? Number.MAX_SAFE_INTEGER));
    return leftIndex - rightIndex;
  });
  const includedBlocks = orderItems([
    ...includedSetItems.map((item) => ({ kind: "set" as const, key: `set-${item.key}`, ids: item.kind === "set" ? [item.set.id] : item.sets.map((set) => set.id), item })),
    ...includedItems.map((item) => ({ kind: "param" as const, key: `param-${item.key}`, ids: item.kind === "param" ? [item.param.id] : item.params.map((param) => param.id), item }))
  ]);
  const excludedBlocks = orderItems([
    ...excludedSetItems.map((item) => ({ kind: "set" as const, key: `set-${item.key}`, ids: item.kind === "set" ? [item.set.id] : item.sets.map((set) => set.id), item })),
    ...excludedItems.map((item) => ({ kind: "param" as const, key: `param-${item.key}`, ids: item.kind === "param" ? [item.param.id] : item.params.map((param) => param.id), item }))
  ]);  const includedSetCount = useMemo(
    () => paramSets.reduce((total, set) => total + set.params.filter((param) => param.processed).length, 0),
    [paramSets]
  );
  const excludedSetCount = excludedNestedParams.length;
  const requiredFieldNames = ["ServiceCode", "srguDepartmentName"];
  const routingCodeAttribute = settings?.rootAttributes.find((attribute) =>
    attribute.name.toLowerCase() === "routingcode"
  );
  const missingRequiredFields = [
    ...requiredFieldNames.filter((name) => !serviceFields.find((field) => field.name === name)?.value.trim()),
    ...(routingCodeAttribute && !routingCodeAttribute.value.trim() ? ["RoutingCode"] : [])
  ];
  const serviceCode = serviceFields.find((field) => field.name === "ServiceCode")?.value.trim() ?? "";
  const srguDepartmentName = serviceFields.find((field) => field.name === "srguDepartmentName")?.value.trim() ?? "";
  const canGenerate = missingRequiredFields.length === 0 && !busy;

  async function analyze() {
    if (!jsonFile || !xsdFile) {
      return;
    }

    setBusy(true);
    setError("");
    try {
      const data = new FormData();
      data.append("jsonFile", jsonFile);
      data.append("xsdFile", xsdFile);

      const response = await fetch(`${API_BASE}/api/analyze`, {
        method: "POST",
        body: data
      });

      if (!response.ok) {
        const payload = await response.json().catch(() => null);
        throw new Error(payload?.error ?? "Не удалось выполнить анализ файлов.");
      }

      const result = (await response.json()) as AnalysisResponse;
      setAnalysis(result);
      setSettings(result.draft.settings);
      setServiceFields(result.draft.serviceFields);
      setParams(result.draft.params);
      setParamSets(result.draft.paramSets);
      setBlockOrder(result.draft.blockOrder ?? [
        ...result.draft.paramSets.map((set) => set.id),
        ...result.draft.params.map((param) => param.id)
      ]);
      setStep("builder");
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Неизвестная ошибка анализа.");
    } finally {
      setBusy(false);
    }
  }

  async function generateVm() {
    if (missingRequiredFields.length > 0) {
      setError(`Заполните обязательные поля: ${missingRequiredFields.join(", ")}.`);
      return;
    }
    setBusy(true);
    setError("");
    try {
      const response = await fetch(`${API_BASE}/api/generate`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          serviceName: analysis?.draft.serviceName,
          settings,
          serviceFields,
          params,
          paramSets,
          blockOrder
        })
      });

      if (!response.ok) {
        const payload = await response.json().catch(() => null);
        throw new Error(payload?.error ?? "Не удалось сформировать VM-шаблон.");
      }

      const blob = await response.blob();
      const link = document.createElement("a");
      link.href = URL.createObjectURL(blob);
      link.download = "vm-template.xml";
      link.click();
      URL.revokeObjectURL(link.href);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Неизвестная ошибка генерации.");
    } finally {
      setBusy(false);
    }
  }

  function chooseFile(setter: (file: File | null) => void) {
    return (event: ChangeEvent<HTMLInputElement>) => {
      setter(event.target.files?.[0] ?? null);
    };
  }

  function updateParam(id: string, patch: Partial<VmParam>) {
    setParams((current) => current.map((item) => (item.id === id ? { ...item, ...patch } : item)));
    setParamSets((current) =>
      current.map((set) => ({
        ...set,
        params: set.params.map((item) => (item.id === id ? { ...item, ...patch } : item))
      }))
    );
  }

  function updateParams(ids: string[], patch: Partial<VmParam>) {
    const selected = new Set(ids);
    setParams((current) => current.map((item) => (selected.has(item.id) ? { ...item, ...patch } : item)));
    setParamSets((current) =>
      current.map((set) => ({
        ...set,
        params: set.params.map((item) => (selected.has(item.id) ? { ...item, ...patch } : item))
      }))
    );
  }

  function copyParams(ids: string[]) {
    const selected = new Set(ids);
    const sources = [
      ...params,
      ...paramSets.flatMap((set) => set.params)
    ].filter((param, index, all) => selected.has(param.id) && all.findIndex((item) => item.id === param.id) === index);
    if (sources.length > 0) {
      setCopiedParams(sources.map((param) => ({ ...param })));
    }
  }

  function copyParam(id: string) {
    copyParams([id]);
  }

  function pasteParamToSet(setId: string) {
    if (copiedParams.length === 0) return;
    const stamp = `${Date.now()}_${Math.random().toString(36).slice(2, 8)}`;
    const copies = copiedParams.map((param, index): VmParam => ({
      ...param,
      id: `manual_param_${stamp}_${index}`,
      processed: true,
      description: param.description ? `${param.description}; копия` : "Скопированный Param"
    }));
    setParamSets((current) => current.map((set) =>
      set.id === setId ? { ...set, params: [...set.params, ...copies] } : set
    ));
  }
  function updateParamSet(id: string, patch: Partial<VmParamSet>) {
    setParamSets((current) => current.map((item) => (item.id === id ? { ...item, ...patch } : item)));
  }

  function moveParam(id: string, direction: -1 | 1) {
    moveBlockIds([id], direction);
    setParams((current) => moveById(current, id, direction));
  }

  function moveParamSetBlock(ids: string[], direction: -1 | 1) {
    moveBlockIds(ids, direction);
    const selected = new Set(ids);
    setParamSets((current) => {
      const moving = current.filter((set) => selected.has(set.id));
      if (moving.length === 0) {
        return current;
      }

      const firstIndex = current.findIndex((set) => selected.has(set.id));
      const rest = current.filter((set) => !selected.has(set.id));
      const restIndex = rest.findIndex((set) => current.indexOf(set) > firstIndex);
      const insertAt = direction < 0
        ? Math.max(0, rest.findIndex((set) => current.indexOf(set) === firstIndex - 1))
        : Math.min(rest.length, restIndex < 0 ? rest.length : restIndex + 1);

      const next = [...rest];
      next.splice(insertAt, 0, ...moving);
      return next;
    });
  }

  function moveParamSetBlockBefore(ids: string[], targetId: string) {
    const selected = new Set(ids);
    if (selected.has(targetId)) {
      return;
    }

    setParamSets((current) => {
      const moving = current.filter((set) => selected.has(set.id));
      if (moving.length === 0) {
        return current;
      }

      const rest = current.filter((set) => !selected.has(set.id));
      const targetIndex = rest.findIndex((set) => set.id === targetId);
      if (targetIndex < 0) {
        return current;
      }

      const next = [...rest];
      next.splice(targetIndex, 0, ...moving);
      return next;
    });
  }

  function moveBlockIds(ids: string[], direction: -1 | 1) {
    const selected = new Set(ids);
    setBlockOrder((current) => {
      const moving = current.filter((id) => selected.has(id));
      if (moving.length === 0) return current;
      const rest = current.filter((id) => !selected.has(id));
      const firstIndex = current.findIndex((id) => selected.has(id));
      const previousId = [...current.slice(0, firstIndex)].reverse().find((id) => !selected.has(id));
      const lastIndex = Math.max(...ids.map((id) => current.indexOf(id)));
      const nextId = current.slice(lastIndex + 1).find((id) => !selected.has(id));
      let insertAt = direction < 0
        ? (previousId ? rest.indexOf(previousId) : 0)
        : (nextId ? rest.indexOf(nextId) + 1 : rest.length);
      insertAt = Math.max(0, Math.min(rest.length, insertAt));
      const next = [...rest];
      next.splice(insertAt, 0, ...moving);
      return next;
    });
  }
  function moveBlocksBefore(ids: string[], targetId: string) {
    const selected = new Set(ids);
    if (selected.size === 0 || selected.has(targetId)) return;
    setBlockOrder((current) => {
      const moving = current.filter((id) => selected.has(id));
      const rest = current.filter((id) => !selected.has(id));
      const targetIndex = rest.indexOf(targetId);
      if (moving.length === 0 || targetIndex < 0) return current;
      const next = [...rest];
      next.splice(targetIndex, 0, ...moving);
      return next;
    });
  }

  function beginBlockDrag(ids: string[]) {
    setDraggedBlockIds(ids);
  }

  function dropBlocksBefore(targetId: string, ids = draggedBlockIds) {
    moveBlocksBefore(ids, targetId);
    setDraggedBlockIds([]);
  }
  function createParamSet() {
    const index = paramSets.length + 1;
    const id = `manual_set_${Date.now()}`;
    setBlockOrder((current) => [...current, id]);
    setParamSets((current) => [
      ...current,
      {
        id,
        name: `Custom${index}`,
        value: `Набор параметров ${index}`,
        params: [],
        condition: "",
        loop: "",
        processed: true
      }
    ]);
  }

  function moveDraggedBlock(processed: boolean, event: DragEvent<HTMLElement>) {
    const setIds = readDraggedSetIds(event);
    if (setIds.length > 0) {
      const selected = new Set(setIds);
      setParamSets((current) => current.map((set) => selected.has(set.id) ? { ...set, processed } : set));
      setDraggedBlockIds([]);
      return;
    }
    moveDraggedParam(processed);
  }
  function moveDraggedParam(processed: boolean) {
    if (draggedParamIds.length === 0) {
      return;
    }

    updateParams(draggedParamIds, { processed });
    setDraggedParamIds([]);
  }

  function moveDraggedParamsToSet(setId: string) {
    if (draggedParamIds.length === 0) return;
    const selected = new Set(draggedParamIds);
    const moving = [
      ...params.filter((param) => selected.has(param.id)),
      ...paramSets.flatMap((set) => set.params.filter((param) => selected.has(param.id)))
    ].filter((param, index, items) => items.findIndex((item) => item.id === param.id) === index)
      .map((param) => ({ ...param, processed: true }));
    setParams((current) => current.filter((param) => !selected.has(param.id)));
    setBlockOrder((current) => current.filter((id) => !selected.has(id)));
    setParamSets((current) => current.map((set) => ({
      ...set,
      params: set.id === setId ? [...set.params.filter((param) => !selected.has(param.id)), ...moving] : set.params.filter((param) => !selected.has(param.id))
    })));
    setDraggedParamIds([]);
  }
  function removeFromSet(setId: string, paramId: string) {
    const owner = paramSets.find((set) => set.id === setId);
    const param = owner?.params.find((item) => item.id === paramId);
    if (!param) {
      return;
    }

    setParamSets((current) =>
      current.map((set) =>
        set.id === setId
          ? { ...set, params: set.params.filter((item) => item.id !== paramId) }
          : set
      )
    );
    setParams((current) => [...current, param]);
    setBlockOrder((current) => current.includes(param.id) ? current : [...current, param.id]);
  }

  return (
    <main className="shell">
      <header className="topbar">
        <div>
          <h1>Конструктор VM шаблонов</h1>
          <p>JSON формы, XSD, сопоставления и сборка XML-шаблона</p>
        </div>
        <nav className="steps" aria-label="Этапы">
          <button className={step === "upload" ? "active" : ""} onClick={() => setStep("upload")}>1. Загрузка</button>
          <button className={step === "builder" ? "active" : ""} onClick={() => analysis && setStep("builder")} disabled={!analysis}>2. Конструктор</button>
        </nav>
      </header>

      {error && <div className="error">{error}</div>}

      {step === "upload" && (
        <section className="uploadGrid">
          <FilePicker
            label="Загрузить JSON формы"
            accept=".json,application/json"
            file={jsonFile}
            onChange={chooseFile(setJsonFile)}
          />
          <FilePicker
            label="Загрузить XSD"
            accept=".xsd,.xml,application/xml,text/xml"
            file={xsdFile}
            onChange={chooseFile(setXsdFile)}
          />
          <div className="actionRow">
            <button className="primary" disabled={!jsonFile || !xsdFile || busy} onClick={analyze}>
              {busy ? "Анализ..." : "Проанализировать"}
            </button>
          </div>
        </section>
      )}

      {step === "mapping" && analysis && (
        <section className="mappingLayout">
          <Panel title="Дерево формы">
            <div className="tree">
              {analysis.form.screens.map((screen) => (
                <details key={screen.id} open>
                  <summary>
                    <span>{screen.id}</span>
                    <strong>{screen.type}</strong>
                    <em>{screen.header || "Без заголовка"}</em>
                  </summary>
                  {screen.components.map((component) => (
                    <details key={component.id} className={component.ignored ? "muted" : ""}>
                      <summary>
                        <span>{component.id}</span>
                        <strong>{component.type}</strong>
                        <em>{component.label || "Без label"}</em>
                      </summary>
                      {component.fields.map((field) => (
                        <div className="leaf" key={field.fieldName}>
                          <span>{field.fieldName}</span>
                          <em>{field.label}</em>
                        </div>
                      ))}
                    </details>
                  ))}
                </details>
              ))}
            </div>
          </Panel>

          <Panel title="Сопоставление">
            <div className="mappingList">
              {analysis.mappings.map((item) => (
                <div className={item.processed ? "mappingItem" : "mappingItem danger"} key={item.formId}>
                  <div>
                    <strong>{item.formId}</strong>
                    <span>{item.formType}</span>
                  </div>
                  <p>{item.formLabel || "Без подписи"}</p>
                  <small>{item.xsdPath ?? "XSD элемент не подобран"}</small>
                </div>
              ))}
            </div>
            <footer className="panelFooter">
              <span>Необработано: {pendingMappings.length}</span>
              <button className="primary" onClick={() => setStep("builder")}>Перейти к конструктору</button>
            </footer>
          </Panel>

          <Panel title="Дерево XSD">
            <div className="tree">
              {analysis.xsd.nodes.map((node) => (
                <XsdTreeNode node={node} key={node.name} />
              ))}
            </div>
          </Panel>
        </section>
      )}

      {step === "builder" && analysis && (
        <section className="builderWizard">
          <div className="builderIntro">
            <div>
              <h2>Настройка VM-шаблона</h2>
              <p>Соберите состав шаблона: добавьте нужные пункты, уберите лишние и сформируйте VM-файл.</p>
              {missingRequiredFields.length > 0 && <p className="requiredHint">Заполните обязательные поля: {missingRequiredFields.join(", ")}.</p>}
            </div>
            <button className="primary" onClick={generateVm} disabled={!canGenerate} title={missingRequiredFields.length > 0 ? `Заполните: ${missingRequiredFields.join(", ")}` : undefined}>
              {busy ? "Формирование..." : "Сформировать VM-шаблон"}
            </button>
          </div>

          <div className="summaryGrid">
            <div><strong className={!serviceCode ? "requiredValue" : undefined}>{serviceCode || "Не заполнен"}</strong><span>Код услуги</span></div>
            <div><strong className={!srguDepartmentName ? "requiredValue" : undefined}>{srguDepartmentName || "Не заполнен"}</strong><span>Наименование ведомства</span></div>
            <div><strong>{includedParams.length + includedSetCount}</strong><span>Пунктов в шаблоне</span></div>
            <div><strong>{excludedParams.length + excludedSetCount}</strong><span>Не добавлены</span></div>
            <div><strong>{pendingMappings.length}</strong><span>Требуют внимания</span></div>
          </div>

          <details className="wideDetails">
            <summary>Реквизиты XML-запроса</summary>
            <div className="fieldGrid compactGrid">
              {serviceFields.map((field, index) => (
                <label className={requiredFieldNames.includes(field.name) && !field.value.trim() ? "compactField requiredField" : "compactField"} key={field.name}>
                  <span>{field.name}</span>
                  <input
                    value={field.value}
                    required={requiredFieldNames.includes(field.name)}
                    aria-invalid={requiredFieldNames.includes(field.name) && !field.value.trim()}
                    onChange={(event) => setServiceFields((current) => current.map((item, itemIndex) => itemIndex === index ? { ...item, value: event.target.value } : item))}
                  />
                </label>
              ))}
            </div>
            {settings && (
              <details className="advancedBox">
                <summary>Namespace и атрибуты корня</summary>
                <div className="fieldGrid">
                  <label className="compactField">
                    <span>Корневой элемент</span>
                    <input value={settings.rootElement} onChange={(event) => setSettings({ ...settings, rootElement: event.target.value })} />
                  </label>
                  <label className="compactField">
                    <span>Namespace</span>
                    <input value={settings.namespace ?? ""} onChange={(event) => setSettings({ ...settings, namespace: event.target.value })} />
                  </label>
                  <label className="compactField">
                    <span>Префикс</span>
                    <input value={settings.prefix} onChange={(event) => setSettings({ ...settings, prefix: event.target.value })} />
                  </label>
                  {settings.rootAttributes.map((attr, index) => (
                    <label className={attr.name.toLowerCase() === "routingcode" && !attr.value.trim() ? "compactField requiredField" : "compactField"} key={`${attr.name}-${index}`}>
                      <span>Атрибут {attr.name}{attr.name.toLowerCase() === "routingcode" ? " *" : ""}</span>
                      <input
                        value={attr.value}
                        required={attr.name.toLowerCase() === "routingcode"}
                        aria-invalid={attr.name.toLowerCase() === "routingcode" && !attr.value.trim()}
                        onChange={(event) => setSettings({
                          ...settings,
                          rootAttributes: settings.rootAttributes.map((item, itemIndex) => itemIndex === index ? { ...item, value: event.target.value } : item)
                        })}
                      />
                    </label>
                  ))}
                </div>
              </details>
            )}
          </details>

          <Panel title="Состав шаблона">
            {false && (
              <section className="scenarioPanel">
                <div>
                  <h3>Сценарий подачи заявления</h3>
                  <span>Сначала выберите, от кого подается заявление. Состав VM-шаблона перестроится под выбранную ветку.</span>
                </div>
                <select value="" onChange={() => undefined}>
                  <option value="">Выберите сценарий</option>
                  {disabledScenarioOptions.map((option) => (
                    <option key={option.value} value={option.value}>{option.label}</option>
                  ))}
                </select>
              </section>
            )}
            {false && (
              <div className="scenarioRequired">
                Выберите сценарий подачи заявления, чтобы собрать состав VM-шаблона.
              </div>
            )}
            <div className="templateBoard">
              <section
                className="dropColumn mutedDrop"
                onDragOver={(event) => event.preventDefault()}
                onDrop={(event) => moveDraggedBlock(false, event)}
              >
                <header>
                  <h3>Не добавлены</h3>
                  <span>{excludedParams.length + excludedSetCount}</span>
                </header>
                <div className="sectionHint">Перетащите сюда пункт, чтобы исключить его из VM.</div>
                <div className="templateList">
                  {excludedParams.length + excludedSetCount === 0 && <div className="emptyState">Все пункты добавлены в шаблон</div>}
                  {excludedSetItems.map((item, index) => (
                    <ParamSetItemCard
                      key={item.key}
                      item={item}
                      showOnlyProcessedParams={false}
                      onChangeSet={updateParamSet}
                      onPasteParam={pasteParamToSet}
                      canPasteParam={copiedParams.length > 0}
                      onChangeParam={updateParam}
                      onCopyParam={copyParam}
                      onCopyParams={copyParams}
                      onChangeParams={updateParams}
                      onDragStart={setDraggedParamIds}
                      onMoveBlock={moveParamSetBlock}
                      onSetDrop={moveParamSetBlockBefore}
                      onParamDropToSet={moveDraggedParamsToSet}
                      upDisabled={index === 0}
                      downDisabled={index === excludedSetItems.length - 1}
                    />
                  ))}
                  {excludedNestedItems.map((item, index) => (
                    <TemplateItemCard
                      key={`nested-${item.key}`}
                      item={item}
                      onChangeParam={updateParam}
                      onCopyParam={copyParam}
                      onCopyParams={copyParams}
                      onChangeParams={updateParams}
                      onDragStart={setDraggedParamIds}
                      onMoveParam={moveParam}
                      upDisabled={index === 0}
                      downDisabled={index === excludedNestedItems.length - 1}
                    />
                  ))}
                  {excludedItems.map((item, index) => (
                    <TemplateItemCard
                      key={item.key}
                      item={item}
                      onChangeParam={updateParam}
                      onCopyParam={copyParam}
                      onCopyParams={copyParams}
                      onChangeParams={updateParams}
                      onDragStart={setDraggedParamIds}
                      onMoveParam={moveParam}
                      upDisabled={index === 0}
                      downDisabled={index === excludedItems.length - 1}
                    />
                  ))}
                </div>
              </section>

              <section
                className="dropColumn activeDrop"
                onDragOver={(event) => event.preventDefault()}
                onDrop={(event) => moveDraggedBlock(true, event)}
              >
                <header>
                  <h3>Будут в VM-шаблоне</h3>
                  <span>{includedParams.length + includedSetCount}</span>
                </header>
                <div className="sectionHint">Пункты из этого списка попадут в итоговый файл.</div>
                <div className="templateList">
                  {includedBlocks.map((block, index) => (
                    <div className="orderedBlock" key={block.key}>
                      <div
                        className="blockDragHandle"
                        draggable
                        title="Зажмите и перетащите блок"
                        onDragStart={(event) => {
                          beginBlockDrag(block.ids);
                          event.dataTransfer.setData("application/x-vm-block-ids", JSON.stringify(block.ids));
                          event.dataTransfer.effectAllowed = "move";
                          if (block.kind === "param") {
                            setDraggedParamIds(block.ids);
                          } else {
                            writeDraggedSetIds(event, block.ids);
                          }
                        }}
                        onDragOver={(event) => event.preventDefault()}
                        onDrop={(event) => {
                          event.preventDefault();
                          event.stopPropagation();
                          const transferred = event.dataTransfer.getData("application/x-vm-block-ids");
                          const ids = transferred ? JSON.parse(transferred) as string[] : draggedBlockIds;
                          dropBlocksBefore(block.ids[0], ids);
                        }}
                      >
                        <span aria-hidden="true">⠿</span>
                        <span>Перетащить блок</span>
                      </div>
                      {block.kind === "set" ? (
                        <ParamSetItemCard
                          item={block.item}
                          showOnlyProcessedParams
                          onChangeSet={updateParamSet}
                          onPasteParam={pasteParamToSet}
                          canPasteParam={copiedParams.length > 0}
                          onChangeParam={updateParam}
                          onCopyParam={copyParam}
                      onCopyParams={copyParams}
                          onChangeParams={updateParams}
                          onDragStart={setDraggedParamIds}
                          onMoveBlock={moveParamSetBlock}
                          onSetDrop={moveParamSetBlockBefore}
                          onParamDropToSet={moveDraggedParamsToSet}
                          upDisabled={index === 0}
                          downDisabled={index === includedBlocks.length - 1}
                        />
                      ) : (
                        <TemplateItemCard
                          item={block.item}
                          onChangeParam={updateParam}
                          onCopyParam={copyParam}
                      onCopyParams={copyParams}
                          onChangeParams={updateParams}
                          onDragStart={setDraggedParamIds}
                          onMoveParam={moveParam}
                          upDisabled={index === 0}
                          downDisabled={index === includedBlocks.length - 1}
                        />
                      )}
                    </div>
                  ))}                </div>
              </section>
            </div>
            <footer className="panelFooter">
              <button onClick={createParamSet}>Создать ParamSet</button>
              <button className="primary" onClick={generateVm} disabled={!canGenerate} title={missingRequiredFields.length > 0 ? `Заполните: ${missingRequiredFields.join(", ")}` : undefined}>
                {busy ? "Формирование..." : "Сформировать VM-шаблон"}
              </button>
            </footer>
          </Panel>
        </section>
      )}
    </main>
  );
}

function FilePicker(props: {
  label: string;
  accept: string;
  file: File | null;
  onChange: (event: ChangeEvent<HTMLInputElement>) => void;
}) {
  return (
    <label className="filePicker">
      <span>{props.label}</span>
      <input type="file" accept={props.accept} onChange={props.onChange} />
      <strong>{props.file?.name ?? "Файл не выбран"}</strong>
    </label>
  );
}

function Panel(props: { title: string; children: ReactNode }) {
  return (
    <section className="panel">
      <h2>{props.title}</h2>
      {props.children}
    </section>
  );
}

function XsdTreeNode({ node }: { node: XsdNode }) {
  const label = [node.kind, node.type, node.minOccurs && `min:${node.minOccurs}`, node.maxOccurs && `max:${node.maxOccurs}`]
    .filter(Boolean)
    .join(" | ");

  if (node.children.length === 0) {
    return (
      <div className="leaf">
        <span>{node.name}</span>
        <em>{label}</em>
        {node.restrictions && <small>{node.restrictions}</small>}
      </div>
    );
  }

  return (
    <details open>
      <summary>
        <span>{node.name}</span>
        <strong>{label}</strong>
      </summary>
      {node.children.map((child, index) => (
        <XsdTreeNode node={child} key={`${child.name}-${index}`} />
      ))}
    </details>
  );
}

function ParamSetItemCard(props: {
  item: TemplateSetItem;
  showOnlyProcessedParams: boolean;
  onChangeSet: (id: string, patch: Partial<VmParamSet>) => void;
  onPasteParam: (setId: string) => void;
  canPasteParam: boolean;
  onChangeParam: (id: string, patch: Partial<VmParam>) => void;
  onCopyParam: (id: string) => void;
  onCopyParams?: (ids: string[]) => void;
  onChangeParams: (ids: string[], patch: Partial<VmParam>) => void;
  onDragStart: (ids: string[]) => void;
  onMoveBlock: (ids: string[], direction: -1 | 1) => void;
  onSetDrop: (ids: string[], targetId: string) => void;
  onParamDropToSet: (setId: string) => void;
  upDisabled: boolean;
  downDisabled: boolean;
}) {
  if (props.item.kind === "set") {
    return (
      <ParamSetSummary
        set={props.item.set}
        showOnlyProcessedParams={props.showOnlyProcessedParams}
        onChangeSet={props.onChangeSet}
        onPasteParam={props.onPasteParam}
        canPasteParam={props.canPasteParam}
        onChangeParam={props.onChangeParam}
        onCopyParam={props.onCopyParam}
        onChangeParams={props.onChangeParams}
        onDragStart={props.onDragStart}
        onMoveBlock={props.onMoveBlock}
        onSetDrop={props.onSetDrop}
        onParamDropToSet={props.onParamDropToSet}
        upDisabled={props.upDisabled}
        downDisabled={props.downDisabled}
      />
    );
  }

  const groupSets = props.item.sets;
  const paramCount = groupSets.reduce((total, set) => total + set.params.filter((param) => param.processed).length, 0);
  const allChecked = groupSets.every((set) => set.processed !== false);

  return (
    <details
      className="setSummary setGroup draggableSet"
      draggable
      onDragStart={(event) => { if (!(event.target as HTMLElement).closest(".templateParam")) writeDraggedSetIds(event, groupSets.map((set) => set.id)); }}
      onDragOver={(event) => event.preventDefault()}
      onDrop={(event) => {
        event.preventDefault();
        props.onSetDrop(readDraggedSetIds(event), groupSets[0].id);
      }}
    >
      <summary>
        <label className="inline includeToggle" onClick={(event) => event.stopPropagation()}>
          <input
            type="checkbox"
            checked={allChecked}
            onChange={(event) => groupSets.forEach((set) => props.onChangeSet(set.id, { processed: event.target.checked }))}
          />
          <span>Добавить</span>
        </label>
        <span className="dragHandle setDragHandle" title="Перетащить ParamSet" aria-hidden="true">⠿</span><span className="typeBadge setBadge">ParamSet</span>
        <strong>{props.item.value}</strong>
        <span>{props.item.sets.length} условий / {paramCount} Param</span>
      </summary>
      <div className="setBlockActions">
        <button title="Выше" onClick={() => props.onMoveBlock(groupSets.map((set) => set.id), -1)} disabled={props.upDisabled}>↑</button>
        <button title="Ниже" onClick={() => props.onMoveBlock(groupSets.map((set) => set.id), 1)} disabled={props.downDisabled}>↓</button>
      </div>
      <div className="setVariantList">
        {groupSets.map((set, index) => (
          <details className="setVariant" key={set.id} title={readableSetCondition(set.condition)}>
            <summary>
              <strong>Вариант {index + 1}</strong>
              <em>{set.condition ?? "без условия"}</em>
              <span>{set.params.filter((param) => param.processed).length} Param</span>
            </summary>
            <ParamSetSummary
              set={set}
              nested
              showOnlyProcessedParams={props.showOnlyProcessedParams}
              onChangeSet={props.onChangeSet}
              onPasteParam={props.onPasteParam}
              canPasteParam={props.canPasteParam}
              onChangeParam={props.onChangeParam}
              onCopyParam={props.onCopyParam}
              onChangeParams={props.onChangeParams}
              onDragStart={props.onDragStart}
              onMoveBlock={props.onMoveBlock}
              onSetDrop={props.onSetDrop}
              onParamDropToSet={props.onParamDropToSet}
              upDisabled
              downDisabled
            />
          </details>
        ))}
      </div>
    </details>
  );
}

function ParamSetSummary(props: {
  set: VmParamSet;
  nested?: boolean;
  showOnlyProcessedParams: boolean;
  onChangeSet: (id: string, patch: Partial<VmParamSet>) => void;
  onPasteParam: (setId: string) => void;
  canPasteParam: boolean;
  onChangeParam: (id: string, patch: Partial<VmParam>) => void;
  onCopyParam: (id: string) => void;
  onChangeParams: (ids: string[], patch: Partial<VmParam>) => void;
  onDragStart: (ids: string[]) => void;
  onMoveBlock: (ids: string[], direction: -1 | 1) => void;
  onSetDrop: (ids: string[], targetId: string) => void;
  onParamDropToSet: (setId: string) => void;
  upDisabled: boolean;
  downDisabled: boolean;
}) {
  const visibleParams = props.showOnlyProcessedParams ? props.set.params.filter((param) => param.processed) : props.set.params;
  const processedCount = props.set.params.filter((param) => param.processed).length;
  const allChecked = props.set.processed !== false;

  const content = (
    <>
      <div className="setSummaryFields">
        <label>
          <span>Техническое имя</span>
          <input value={props.set.name} onChange={(event) => props.onChangeSet(props.set.id, { name: event.target.value })} />
        </label>
        <label>
          <span>Название блока</span>
          <input value={props.set.value} onChange={(event) => props.onChangeSet(props.set.id, { value: event.target.value })} />
        </label>
      </div>
      <div className="setClipboardActions">
        <button type="button" onClick={() => props.onPasteParam(props.set.id)} disabled={!props.canPasteParam}>Вставить скопированный Param</button>
      </div>
      {props.set.params.length === 0 && <div className="emptySetDrop">Перетащите Param в этот ParamSet</div>}
      {visibleParams.map((param) => (
        <ParamCard
          key={param.id}
          param={param}
          compact
          onChange={(patch) => props.onChangeParam(param.id, patch)}
          onCopy={() => props.onCopyParam(param.id)}
          onDragStart={() => props.onDragStart([param.id])}
          onMoveUp={() => undefined}
          onMoveDown={() => undefined}
          upDisabled
          downDisabled
        />
      ))}
    </>
  );

  if (props.nested) {
    return <div className="setNestedBody" onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); event.stopPropagation(); props.onParamDropToSet(props.set.id); }}>{content}</div>;
  }

  return (
    <details
      className={props.nested ? "setSummary" : "setSummary draggableSet"}
      draggable={!props.nested}
      onDragStart={(event) => { if (!props.nested && !(event.target as HTMLElement).closest(".templateParam")) writeDraggedSetIds(event, [props.set.id]); }}
      onDragOver={(event) => !props.nested && event.preventDefault()}
      onDrop={(event) => {
        event.preventDefault();
        event.stopPropagation();
        const setIds = readDraggedSetIds(event);
        if (!props.nested && setIds.length > 0) {
          props.onSetDrop(setIds, props.set.id);
        } else {
          props.onParamDropToSet(props.set.id);
        }
      }}
    >
      <summary>
        <label className="inline includeToggle" onClick={(event) => event.stopPropagation()}>
          <input
            type="checkbox"
            checked={allChecked}
            onChange={(event) => props.onChangeSet(props.set.id, { processed: event.target.checked })}
          />
          <span>Добавить</span>
        </label>
        <span className="dragHandle setDragHandle" title="Перетащить ParamSet" aria-hidden="true">⠿</span><span className="typeBadge setBadge">ParamSet</span>
        <strong>{props.set.value}</strong>
        <span>{processedCount} Param</span>
        {!props.nested && (
          <div className="moveButtons" onClick={(event) => event.stopPropagation()}>
            <button title="Выше" onClick={() => props.onMoveBlock([props.set.id], -1)} disabled={props.upDisabled}>↑</button>
            <button title="Ниже" onClick={() => props.onMoveBlock([props.set.id], 1)} disabled={props.downDisabled}>↓</button>
          </div>
        )}
      </summary>
      {content}
    </details>
  );
}

function TemplateItemCard(props: {
  item: TemplateParamItem;
  upDisabled: boolean;
  downDisabled: boolean;
  onChangeParam: (id: string, patch: Partial<VmParam>) => void;
  onCopyParam: (id: string) => void;
  onCopyParams: (ids: string[]) => void;
  onChangeParams: (ids: string[], patch: Partial<VmParam>) => void;
  onDragStart: (ids: string[]) => void;
  onMoveParam: (id: string, direction: -1 | 1) => void;
}) {
  if (props.item.kind === "param") {
    const param = props.item.param;
    return (
      <ParamCard
        param={param}
        onChange={(patch) => props.onChangeParam(param.id, patch)}
        onCopy={() => props.onCopyParam(param.id)}
        onDragStart={() => props.onDragStart([param.id])}
        onMoveUp={() => props.onMoveParam(param.id, -1)}
        onMoveDown={() => props.onMoveParam(param.id, 1)}
        upDisabled={props.upDisabled}
        downDisabled={props.downDisabled}
      />
    );
  }

  const groupParams = props.item.params;

  return (
    <ParamGroupCard
      name={props.item.name}
      params={groupParams}
      onChangeParam={props.onChangeParam}
      onCopyParam={props.onCopyParam}
      onCopyParams={props.onCopyParams}
      onChangeAll={(processed) => props.onChangeParams(groupParams.map((param) => param.id), { processed })}
      onDragStart={() => props.onDragStart(groupParams.map((param) => param.id))}
      onMoveParam={props.onMoveParam}
    />
  );
}

function ParamGroupCard(props: {
  name: string;
  params: VmParam[];
  onChangeParam: (id: string, patch: Partial<VmParam>) => void;
  onCopyParam: (id: string) => void;
  onCopyParams: (ids: string[]) => void;
  onChangeAll: (processed: boolean) => void;
  onDragStart: () => void;
  onMoveParam: (id: string, direction: -1 | 1) => void;
}) {
  const checkedCount = props.params.filter((param) => param.processed).length;
  const allChecked = checkedCount === props.params.length;

  return (
    <article className="param templateParam paramGroup">
      <div className="paramCompactRow groupRow">
        <label className="inline includeToggle">
          <input
            type="checkbox"
            checked={allChecked}
            ref={(input) => {
              if (input) {
                input.indeterminate = checkedCount > 0 && !allChecked;
              }
            }}
            onChange={(event) => props.onChangeAll(event.target.checked)}
          />
          <span>Добавить</span>
        </label>
        <span className="dragHandle" title="Перетащить" aria-hidden="true">⠿</span>
        <span className="typeBadge paramBadge">Param</span>
        <div className="paramCompactText">
          <strong>{props.name}</strong>
          <span>{props.params.length} вариантов ответа</span>
        </div>
        <button type="button" className="copyParamButton" onClick={() => props.onCopyParams(props.params.map((param) => param.id))}>Копировать</button>
      </div>
      <details className="advancedBox compactAdvanced paramEditDetails">
        <summary>Показать варианты</summary>
        <div className="answerList">
          {props.params.map((param, index) => (
            <label className="answerItem" key={param.id}>
              <input
                type="checkbox"
                checked={param.processed}
                onChange={(event) => props.onChangeParam(param.id, { processed: event.target.checked })}
              />
              <span>{param.value}</span>
              {param.condition && <em>{param.condition}</em>}
              <span className="answerMove">
                <button type="button" title="Копировать Param" onClick={(event) => { event.preventDefault(); props.onCopyParam(param.id); }}>Копировать</button>
                <button type="button" title="Выше" onClick={() => props.onMoveParam(param.id, -1)} disabled={index === 0}>↑</button>
                <button type="button" title="Ниже" onClick={() => props.onMoveParam(param.id, 1)} disabled={index === props.params.length - 1}>↓</button>
              </span>
            </label>
          ))}
        </div>
      </details>
    </article>
  );
}

function ParamCard(props: {
  param: VmParam;
  compact?: boolean;
  upDisabled: boolean;
  downDisabled: boolean;
  onChange: (patch: Partial<VmParam>) => void;
  onCopy: () => void;
  onDragStart: () => void;
  onMoveUp: () => void;
  onMoveDown: () => void;
}) {
  return (
    <article
      className={props.compact ? "param compact templateParam" : "param templateParam"}
      draggable={Boolean(props.compact)}
      onDragStart={props.onDragStart}
    >
      <div className="paramCompactRow">
        <label className="inline includeToggle">
          <input
            type="checkbox"
            checked={props.param.processed}
            onChange={(event) => props.onChange({ processed: event.target.checked })}
          />
          <span>Добавить</span>
        </label>
        <span className="dragHandle" title="Перетащить" aria-hidden="true">⠿</span>
        <span className="typeBadge paramBadge">Param</span>
        <div className="paramCompactText">
          <strong>{props.param.name}</strong>
          <span>{props.param.value}</span>
        </div>
        <button type="button" className="copyParamButton" onClick={props.onCopy}>Копировать</button>
        {!props.compact && (
          <div className="moveButtons">
            <button title="Выше" onClick={props.onMoveUp} disabled={props.upDisabled}>↑</button>
            <button title="Ниже" onClick={props.onMoveDown} disabled={props.downDisabled}>↓</button>
          </div>
        )}
      </div>
      <details className="advancedBox compactAdvanced paramEditDetails">
        <summary>Редактировать</summary>
        <label>
          <span>Название в заявлении</span>
          <input value={props.param.name} onChange={(event) => props.onChange({ name: event.target.value })} />
        </label>
        <label>
          <span>Значение из формы / VTL</span>
          <input value={props.param.value} onChange={(event) => props.onChange({ value: event.target.value })} />
        </label>
        <label>
          <span>Условие добавления Param</span>
          <input value={props.param.condition ?? ""} onChange={(event) => props.onChange({ condition: event.target.value })} />
        </label>
        <label>
          <span>Комментарий</span>
          <input value={props.param.description ?? ""} onChange={(event) => props.onChange({ description: event.target.value })} />
        </label>
      </details>
    </article>
  );
}

function groupTemplateItems(params: VmParam[]): TemplateParamItem[] {
  const byName = new Map<string, VmParam[]>();
  params.forEach((param) => {
    const key = normalizeParamName(param.name);
    byName.set(key, [...(byName.get(key) ?? []), param]);
  });

  const used = new Set<string>();
  const items: TemplateParamItem[] = [];

  params.forEach((param) => {
    if (isApplicantQuestionAnswerParam(param)) {
      items.push({ kind: "param", key: param.id, param });
      return;
    }

    const nameKey = normalizeParamName(param.name);
    if (used.has(nameKey)) {
      return;
    }

    const group = byName.get(nameKey) ?? [param];
    used.add(nameKey);

    if (group.length > 1) {
      items.push({ kind: "group", key: `group:${nameKey}:${group.map((item) => item.id).join("|")}`, name: param.name, params: group });
      return;
    }

    items.push({ kind: "param", key: param.id, param });
  });

  return items;
}

function normalizeParamName(name: string) {
  return name.trim().replace(/\s+/g, " ").toLocaleLowerCase("ru-RU");
}

function writeDraggedSetIds(event: DragEvent, ids: string[]) {
  event.stopPropagation();
  event.dataTransfer.effectAllowed = "move";
  event.dataTransfer.setData("application/x-vm-param-set-ids", JSON.stringify(ids));
}

function readDraggedSetIds(event: DragEvent) {
  try {
    const raw = event.dataTransfer.getData("application/x-vm-param-set-ids");
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed.filter((id): id is string => typeof id === "string") : [];
  } catch {
    return [];
  }
}

function isApplicantQuestionAnswerParam(param: VmParam) {
  return /^\s*#if\(\$c3\s*&&\s*\$c3\s*==\s*'[^']+'\)\s*$/.test(param.condition ?? "");
}

function readApplicantScenarioOptions(params: VmParam[]) {
  const options = params
    .filter(isApplicantQuestionParam)
    .map((param) => ({ label: param.value, value: readApplicantConditionValue(param.condition) }))
    .filter((option): option is { label: string; value: string } => Boolean(option.value));

  return Array.from(new Map(options.map((option) => [option.value, option])).values());
}

function isApplicantQuestionParam(param: VmParam) {
  return normalizeParamName(param.name).includes("за кого") &&
    normalizeParamName(param.name).includes("заявлен");
}

function readApplicantConditionValue(condition?: string) {
  return condition?.match(/\$c3\s*==\s*'([^']+)'/)?.[1] ?? "";
}

function matchesApplicantScenario(condition: string | undefined, selectedValue: string) {
  if (!selectedValue) {
    return true;
  }

  if (condition?.includes("$c57") && !isRepresentativeScenario(selectedValue)) {
    return false;
  }

  const values = Array.from(condition?.matchAll(/\$c3\s*==\s*'([^']+)'/g) ?? []).map((match) => match[1]);
  return values.length === 0 || values.includes(selectedValue);
}

function isRepresentativeScenario(value: string) {
  return value.toLocaleLowerCase("ru-RU").includes("представ");
}

function shouldKeepForApplicantScenario(param: VmParam, selectedValue: string) {
  if (!selectedValue) {
    return true;
  }

  if (isApplicantQuestionParam(param)) {
    return readApplicantConditionValue(param.condition) === selectedValue;
  }

  return matchesApplicantScenario(param.condition, selectedValue);
}

function readableSetCondition(condition?: string) {
  if (!condition) {
    return "Всегда добавляется, если блок заполнен";
  }

  if (condition.includes("$c3 == 'Заявитель'")) {
    return "Когда заявление подает сам заявитель";
  }

  if (condition.includes("$c3 == 'Представитель'") && condition.includes("$c57 == '1'")) {
    return "Когда заявление подает представитель, сценарий 1";
  }

  if (condition.includes("$c3 == 'Представитель'") && condition.includes("$c57 == '2'")) {
    return "Когда заявление подает представитель, сценарий 2";
  }

  if (condition.includes("$c3 == 'Представитель'") && condition.includes("$c57 == '3'")) {
    return "Когда заявление подает представитель, сценарий 3";
  }

  return "Условие заполнения из формы";
}

function groupParamSetItems(sets: VmParamSet[]): TemplateSetItem[] {
  const byTitle = new Map<string, VmParamSet[]>();
  sets.forEach((set) => {
    const key = normalizeParamName(set.value);
    byTitle.set(key, [...(byTitle.get(key) ?? []), set]);
  });

  const used = new Set<string>();
  const items: TemplateSetItem[] = [];

  sets.forEach((set) => {
    const titleKey = normalizeParamName(set.value);
    if (used.has(titleKey)) {
      return;
    }

    const group = byTitle.get(titleKey) ?? [set];
    used.add(titleKey);

    if (group.length > 1) {
      items.push({ kind: "group", key: `set-group:${titleKey}:${group.map((item) => item.id).join("|")}`, value: set.value, sets: group });
      return;
    }

    items.push({ kind: "set", key: set.id, set });
  });

  return items;
}

function moveById<T extends { id: string }>(items: T[], id: string, direction: -1 | 1) {
  const index = items.findIndex((item) => item.id === id);
  const target = index + direction;
  if (index < 0 || target < 0 || target >= items.length) {
    return items;
  }

  const next = [...items];
  const [item] = next.splice(index, 1);
  next.splice(target, 0, item);
  return next;
}
