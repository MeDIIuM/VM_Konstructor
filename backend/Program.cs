using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyHeader().AllowAnyMethod().AllowAnyOrigin());
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.WriteIndented = true;
});

var app = builder.Build();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/api/analyze", async (HttpRequest request) =>
{
    if (!request.HasFormContentType)
    {
        return Results.BadRequest(new { error = "Ожидалась multipart/form-data форма с файлами jsonFile и xsdFile." });
    }

    var form = await request.ReadFormAsync();
    var jsonFile = form.Files.GetFile("jsonFile");
    var xsdFile = form.Files.GetFile("xsdFile");

    if (jsonFile is null || xsdFile is null)
    {
        return Results.BadRequest(new { error = "Загрузите один JSON формы и один XSD файл." });
    }

    try
    {
        await using var jsonStream = jsonFile.OpenReadStream();
        using var json = await JsonDocument.ParseAsync(jsonStream, new JsonDocumentOptions { AllowTrailingCommas = true });

        await using var xsdStream = xsdFile.OpenReadStream();
        var xsd = await XDocument.LoadAsync(xsdStream, LoadOptions.None, CancellationToken.None);

        var analyzer = new FormAnalyzer();
        var response = analyzer.Analyze(json.RootElement, xsd);

        return Results.Ok(response);
    }
    catch (JsonException exception)
    {
        return Results.BadRequest(new { error = $"Некорректный JSON формы: {exception.Message}" });
    }
    catch (System.Xml.XmlException exception)
    {
        return Results.BadRequest(new { error = $"Некорректная XSD-схема: {exception.Message}" });
    }
}).DisableAntiforgery();

app.MapPost("/api/generate", (GenerateVmRequest request) =>
{
    var requiredFields = new[] { "ServiceCode", "srguDepartmentName" };
    var missingFields = requiredFields.Where(requiredName =>
        string.IsNullOrWhiteSpace(request.ServiceFields.FirstOrDefault(field =>
            string.Equals(field.Name, requiredName, StringComparison.OrdinalIgnoreCase))?.Value)).ToList();
    var routingCode = request.Settings?.RootAttributes.FirstOrDefault(attribute =>
        attribute.Name.Equals("RoutingCode", StringComparison.OrdinalIgnoreCase));
    if (routingCode is not null && string.IsNullOrWhiteSpace(routingCode.Value))
    {
        missingFields.Add("RoutingCode");
    }
    if (missingFields.Count > 0)
    {
        return Results.BadRequest(new { error = $"Заполните обязательные поля: {string.Join(", ", missingFields)}." });
    }
    var generator = new VmGenerator();
    var xml = generator.Generate(request);
    return Results.File(Encoding.UTF8.GetBytes(xml), "application/xml", "vm-template.xml");
});

app.MapFallbackToFile("index.html");

app.Run();

public sealed record AnalysisResponse(
    FormTree Form,
    XsdTree Xsd,
    List<MappingItem> Mappings,
    VmDraft Draft);

public sealed record FormTree(
    string? Service,
    string? ServiceName,
    List<FormScreen> Screens);

public sealed record FormScreen(
    string Id,
    string Type,
    string Header,
    List<FormComponent> Components);

public sealed record FormComponent(
    string Id,
    string Type,
    string Label,
    bool Ignored,
    List<FormField> Fields);

public sealed record FormField(string FieldName, string Label);

public sealed record XsdTree(List<XsdNode> Nodes);

public sealed record XsdNode(
    string Name,
    string Kind,
    string? Type,
    string? MinOccurs,
    string? MaxOccurs,
    string? Restrictions,
    List<XsdNode> Children);

public sealed record MappingItem(
    string FormId,
    string FormLabel,
    string FormType,
    string? XsdPath,
    bool Processed);

public sealed record VmDraft(
    string? ServiceName,
    VmDocumentSettings Settings,
    List<ServiceField> ServiceFields,
    List<VmParam> Params,
    List<VmParamSet> ParamSets,
    List<string>? BlockOrder);

public sealed record VmDocumentSettings(
    string RootElement,
    string? Namespace,
    string Prefix,
    List<ServiceField> RootAttributes);

public sealed record ServiceField(string Name, string Value);

public sealed record VmParam(
    string Id,
    string Name,
    string Value,
    string? Condition,
    string? Description,
    bool Processed);

public sealed record VmParamSet(
    string Id,
    string Name,
    string Value,
    List<VmParam> Params,
    string? Condition,
    string? Loop,
    string? InnerLoop = null,
    bool Processed = true);

public sealed record GenerateVmRequest(
    string? ServiceName,
    VmDocumentSettings? Settings,
    List<ServiceField> ServiceFields,
    List<VmParam> Params,
    List<VmParamSet> ParamSets,
    List<string>? BlockOrder);

public sealed class FormAnalyzer
{
    private static readonly HashSet<string> IgnoredTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "InfoScr", "CuratorInfo", "PersonInfo", "Redirect", "LabelSection",
        "ValueCalculator", "MiniApp"
    };

    public AnalysisResponse Analyze(JsonElement root, XDocument xsd)
    {
        var components = ReadComponents(root);
        var screens = ReadScreens(root, components);
        var xsdTree = new XsdTree(ReadXsdNodes(xsd));
        var draft = BuildDraft(root, screens, xsd);
        var mappings = BuildMappings(screens, xsdTree, draft);

        var service = ReadString(root, "service");
        var serviceName = ReadString(root, "serviceName");

        return new AnalysisResponse(
            new FormTree(service, serviceName, screens),
            xsdTree,
            mappings,
            draft);
    }

    private static Dictionary<string, JsonElement> ReadComponents(JsonElement root)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetArray(root, "applicationFields", out var fields))
        {
            return result;
        }

        foreach (var component in fields.EnumerateArray())
        {
            var id = ReadString(component, "id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                result[id] = component;
            }
        }

        return result;
    }

    private static List<FormScreen> ReadScreens(JsonElement root, Dictionary<string, JsonElement> components)
    {
        var result = new List<FormScreen>();
        if (!TryGetArray(root, "screens", out var screens))
        {
            return result;
        }

        foreach (var screen in screens.EnumerateArray())
        {
            var screenComponents = new List<FormComponent>();
            if (TryGetArray(screen, "components", out var ids))
            {
                foreach (var idElement in ids.EnumerateArray())
                {
                    var id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                    if (id is null || !components.TryGetValue(id, out var component))
                    {
                        continue;
                    }

                    var type = ReadString(component, "type") ?? "";
                    screenComponents.Add(new FormComponent(
                        id,
                        type,
                        CleanLabel(ReadString(component, "label") ?? ReadString(component, "name") ?? ""),
                        IgnoredTypes.Contains(type) || ReadBool(component, "notUseInVm") || IsComponentHidden(component),
                        ReadFields(component)));
                }
            }

            result.Add(new FormScreen(
                ReadString(screen, "id") ?? "",
                ReadString(screen, "type") ?? "",
                CleanLabel(ReadString(screen, "header") ?? ReadString(screen, "name") ?? ""),
                screenComponents));
        }

        return result;
    }

    private static List<FormField> ReadFields(JsonElement component)
    {
        var result = new List<FormField>();
        if (!component.TryGetProperty("fields", out var fields) &&
            (!component.TryGetProperty("attrs", out var attrs) ||
             !attrs.TryGetProperty("fields", out fields)))
        {
            return result;
        }

        if (fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in fields.EnumerateObject())
            {
                if (item.Value.ValueKind == JsonValueKind.Object)
                {
                    result.Add(new FormField(
                        item.Name,
                        CleanLabel(ReadString(item.Value, "label") ?? item.Name)));
                }
            }
        }
        else if (fields.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in fields.EnumerateArray())
            {
                result.Add(new FormField(
                    ReadString(item, "fieldName") ?? ReadString(item, "name") ?? "",
                    CleanLabel(ReadString(item, "label") ?? "")));
            }
        }

        return result;
    }

    private static List<XsdNode> ReadXsdNodes(XDocument xsd)
    {
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var roots = xsd.Root?.Elements(xs + "element").ToList() ?? [];
        if (roots.Count == 0)
        {
            roots = xsd.Descendants(xs + "element").Where(e => e.Parent?.Name == xs + "schema").ToList();
        }

        return roots.Select(e => ReadXsdNode(e, xs)).ToList();
    }

    private static XsdNode ReadXsdNode(XElement element, XNamespace xs)
    {
        var children = new List<XsdNode>();

        foreach (var attr in element.Elements(xs + "complexType")
                     .Elements(xs + "attribute"))
        {
            children.Add(new XsdNode(
                attr.Attribute("name")?.Value ?? "",
                "attribute",
                attr.Attribute("type")?.Value,
                null,
                null,
                null,
                []));
        }

        var elementChildren = element.Elements(xs + "complexType")
            .Descendants(xs + "element")
            .Where(e => e.Parent?.Name == xs + "sequence" || e.Parent?.Name == xs + "choice" || e.Parent?.Name == xs + "all");

        foreach (var child in elementChildren)
        {
            children.Add(ReadXsdNode(child, xs));
        }

        var restrictions = element.Descendants(xs + "restriction")
            .Select(r =>
            {
                var baseType = r.Attribute("base")?.Value;
                var facets = r.Elements().Select(f => $"{f.Name.LocalName}={f.Attribute("value")?.Value}");
                return string.Join("; ", new[] { baseType }.Where(v => !string.IsNullOrWhiteSpace(v)).Concat(facets));
            })
            .Where(v => !string.IsNullOrWhiteSpace(v));

        return new XsdNode(
            element.Attribute("name")?.Value ?? element.Attribute("ref")?.Value ?? "",
            "element",
            element.Attribute("type")?.Value,
            element.Attribute("minOccurs")?.Value,
            element.Attribute("maxOccurs")?.Value,
            string.Join("; ", restrictions),
            children);
    }

    private static VmDraft BuildDraft(JsonElement root, List<FormScreen> screens, XDocument xsd)
    {
        var serviceName = ReadString(root, "serviceName");
        var settings = ReadDocumentSettings(xsd);
        var fields = new List<ServiceField>
        {
            new("OrderId", "$orderId"),
            new("ServiceCode", ""),
            new("Name", serviceName ?? "$serviceName"),
            new("OKATO", "0"),
            new("srguDepartmentId", "0"),
            new("srguDepartmentName", ""),
            new("srguServiceId", "$targetId"),
            new("srguServiceName", serviceName ?? "$serviceName"),
            new("srguServicePassportId", "$serviceId"),
            new("srguServicePassportName", serviceName ?? "$serviceName"),
            new("UserId", "$oid"),
            new("OKTMO", "0"),
            new("ApplicationDate", "$dateTool.get(\"yyyy-MM-dd'T'HH:mm:ssXXX\")"),
            new("UserLocation", "Россия"),
            new("DepartmentEGRN", "0")
        };

        var paramId = 1;
        var docId = 1;
        var repeatId = 1;
        var parameters = new List<VmParam>();
        var sets = new List<VmParamSet>();

        foreach (var screen in screens)
        {
            foreach (var component in screen.Components.Where(c => !c.Ignored))
            {
                switch (component.Type)
                {
                    case "QuestionScr":
                        foreach (var answer in ReadQuestionAnswers(root, component.Id))
                        {
                            parameters.Add(new VmParam(
                                $"p{paramId++}",
                                screen.Header,
                                answer.Label,
                                $"#if(${component.Id} && ${component.Id} == '{EscapeVelocity(answer.Value)}')",
                                $"Экран {screen.Id}; Ответ квиза {component.Id}",
                                true));
                        }
                        break;
                    case "StringInput":
                    case "TextArea":
                        var stringValue = $"${component.Id}.replace('&quot;','''')";
                        var stringName = screen.Type.Equals("CUSTOM", StringComparison.OrdinalIgnoreCase) &&
                                         screen.Header.Equals("Укажите данные получателя услуги", StringComparison.OrdinalIgnoreCase)
                            ? component.Label
                            : JoinName(screen.Header, component.Label);
                        parameters.Add(new VmParam(
                            $"p{paramId++}",
                            stringName,
                            stringValue,
                            FilledCondition($"${component.Id}"),
                            $"Экран {screen.Id}; Компонент {component.Id} ({component.Type})",
                            true));
                        break;
                    case "RadioInput":
                        foreach (var option in ReadSupportedValues(root, component.Id))
                        {
                            parameters.Add(new VmParam(
                                $"p{paramId++}",
                                JoinName(screen.Header, component.Label),
                                option.Label,
                                $"#if(${component.Id} && ${component.Id} == '{EscapeVelocity(option.Value)}')",
                                $"Экран {screen.Id}; Вариант RadioInput {component.Id}",
                                true));
                        }
                        break;
                    case "DropDown":
                        parameters.Add(SimpleParam(ref paramId, screen, component, $"${component.Id}['text']", $"${component.Id}"));
                        break;
                    case "Lookup":
                        parameters.Add(SimpleParam(ref paramId, screen, component, $"${component.Id}"));
                        break;
                    case "DateInput":
                        parameters.Add(SimpleParam(ref paramId, screen, component, $"$dateTool.format('dd.MM.yyyy',$dateTool.toDate('yyyy-MM-dd',${component.Id}))"));
                        break;
                    case "AddressInput":
                        parameters.Add(SimpleParam(ref paramId, screen, component, $"${component.Id}['fullAddress']", $"${component.Id}['fullAddress']"));
                        break;
                    case "ConfirmAddress":
                        var addressValue = $"${component.Id}['address']['fullAddress']";
                        parameters.Add(new VmParam(
                            $"p{paramId++}",
                            InferAddressName(root, component.Id),
                            addressValue,
                            FilledCondition(addressValue),
                            $"Экран {screen.Id}; Компонент {component.Id} ({component.Type})",
                            true));
                        break;
                    case "ConfirmContact":
                        var contactName = InferContactName(root, component.Id);
                        parameters.Add(new VmParam(
                            $"p{paramId++}",
                            JoinName(screen.Header, contactName),
                            $"${component.Id}",
                            FilledCondition($"${component.Id}"),
                            $"Экран {screen.Id}; Компонент {component.Id} ({component.Type})",
                            true));
                        break;
                    case "ConfirmPersonalUserData":
                        foreach (var field in PersonalDataFields())
                        {
                            var value = $"${component.Id}['storedValues']['{field.Key}']";
                            parameters.Add(new VmParam(
                                $"p{paramId++}",
                                field.Label,
                                value,
                                FilledCondition(value),
                                $"Экран {screen.Id}; Поле персональных данных {component.Id}.{field.Key}",
                                true));
                        }
                        break;
                    case "ConfirmLegalData":
                        foreach (var field in LegalDataFields(screen.Header))
                        {
                            var conditionValue = $"${component.Id}['storedValues']['{field.Key}']";
                            var value = field.Key == "fullName"
                                ? $"{conditionValue}.replace('&quot;','''')"
                                : conditionValue;
                            parameters.Add(new VmParam(
                                $"p{paramId++}",
                                field.Label,
                                value,
                                FilledCondition(conditionValue),
                                $"Экран {screen.Id}; Поле данных организации {component.Id}.{field.Key}",
                                true));
                        }
                        break;
                    case "ConfirmChildData":
                        foreach (var field in ChildDataFields())
                        {
                            var value = $"${component.Id}['storedValues']['{field.Key}']";
                            parameters.Add(new VmParam(
                                $"p{paramId++}",
                                JoinName(screen.Header, field.Label),
                                value,
                                FilledCondition(value),
                                $"Экран {screen.Id}; Поле данных ребенка {component.Id}.{field.Key}",
                                true));
                        }
                        break;
                    case "DocInput":
                        foreach (var field in component.Fields)
                        {
                            var value = $"${component.Id}['{field.FieldName}']";
                            parameters.Add(new VmParam(
                                $"p{paramId++}",
                                JoinName(screen.Header, component.Label, field.Label),
                                value,
                                FilledCondition(value),
                                $"Экран {screen.Id}; Поле документа {component.Id}.{field.FieldName}",
                                true));
                        }
                        break;
                    case "FileUploadComponent":
                        if (!screen.Type.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        foreach (var upload in ReadFileUploads(root, component.Id))
                        {
                            var uploadCondition = $"#if($dev['uploadId'] == \"{EscapeVelocity(upload.UploadId)}\")";
                            var uploadSetCondition = $"#if(${component.Id} && ${component.Id} != '')";
                            if (!string.IsNullOrWhiteSpace(upload.Condition))
                            {
                                uploadSetCondition = CombineConditions(upload.Condition, uploadSetCondition);
                            }
                            sets.Add(new VmParamSet(
                                $"set{docId}",
                                $"doc{docId}",
                                upload.Title,
                                [
                                    new VmParam($"p{paramId++}", "Наименование файла", "$fi['fileName']", uploadCondition, $"Файл {component.Id}; uploadId {upload.UploadId}", true)
                                ],
                                uploadSetCondition,
                                null,
                                $"#foreach($dev in ${component.Id}['uploads'])\n#foreach($fi in $dev['value'])"));
                            docId++;
                        }
                        break;
                    case "RepeatableFields":
                    case "ChildrenList":
                        var variable = component.Type == "ChildrenList" ? "child" : $"var{repeatId++}";
                        var setName = component.Type == "ChildrenList" ? "Child" : $"Var{repeatId}";
                        var setValue = component.Type == "ChildrenList" ? "Сведения о детях" : screen.Header;
                        var setCondition = $"#if(${component.Id} && ${component.Id} != '' && ${component.Id} != $null)";
                        var setLoop = $"#foreach(${variable} in ${component.Id})";
                        var variableMatch = Regex.Match(setValue, @"\$\{([^}]+)\}");
                        List<(string Condition, string Text)> variants = variableMatch.Success
                            ? ReadLinkedValueVariants(root, screen.Id, variableMatch.Groups[1].Value)
                            : [];

                        if (variants.Count > 0)
                        {
                            foreach (var variant in variants)
                            {
                                sets.Add(new VmParamSet(
                                    $"set_repeat_{screen.Id}_{sets.Count + 1}",
                                    setName,
                                    setValue.Replace(variableMatch.Value, variant.Text),
                                    BuildRepeatableParams(root, screens, screen, component, variable, ref paramId),
                                    CombineConditions(variant.Condition, setCondition),
                                    setLoop));
                            }
                        }
                        else
                        {
                            sets.Add(new VmParamSet(
                                $"set_repeat_{repeatId}",
                                setName,
                                setValue,
                                BuildRepeatableParams(root, screens, screen, component, variable, ref paramId),
                                setCondition,
                                setLoop));
                        }
                        break;
                    default:
                        if (component.Fields.Count > 0)
                        {
                            foreach (var field in component.Fields)
                            {
                                var value = $"${component.Id}['{field.FieldName}']";
                                parameters.Add(new VmParam(
                                    $"p{paramId++}",
                                    JoinName(screen.Header, component.Label, field.Label),
                                    value,
                                    FilledCondition(value),
                                    $"Экран {screen.Id}; Поле компонента {component.Id}.{field.FieldName}",
                                    true));
                            }
                        }
                        else
                        {
                            parameters.Add(SimpleParam(ref paramId, screen, component, $"${component.Id}"));
                        }
                        break;
                }
            }
        }

        parameters = ExpandLinkedValueParams(root, screens, parameters, ref paramId);

        var applicantSets = BuildApplicantParamSets(root, screens, parameters, ref paramId, out var groupedApplicantParamIds);
        if (applicantSets.Count > 0)
        {
            parameters.RemoveAll(param => groupedApplicantParamIds.Contains(param.Id));
            sets.InsertRange(0, applicantSets);
        }

        var documentSetIds = sets
            .Where(IsDocumentParamSet)
            .Select(set => set.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var blockOrder = sets.Where(set => !documentSetIds.Contains(set.Id)).Select(set => set.Id)
            .Concat(parameters.Select(param => param.Id))
            .Concat(sets.Where(set => documentSetIds.Contains(set.Id)).Select(set => set.Id))
            .ToList();

        return new VmDraft(serviceName, settings, fields, parameters, sets, blockOrder);
    }

    private static bool IsDocumentParamSet(VmParamSet set) =>
        set.InnerLoop?.Contains("['uploads']", StringComparison.OrdinalIgnoreCase) == true ||
        set.Params.Any(param => param.Description?.StartsWith("Файл ", StringComparison.OrdinalIgnoreCase) == true);
    private static VmDocumentSettings ReadDocumentSettings(XDocument xsd)
    {
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var schema = xsd.Root;
        var root = schema?.Elements(xs + "element").FirstOrDefault();
        var rootName = root?.Attribute("name")?.Value ?? "Request";
        var ns = schema?.Attribute("targetNamespace")?.Value;
        var attrs = root?
            .Elements(xs + "complexType")
            .Elements(xs + "attribute")
            .Select(a => new ServiceField(a.Attribute("name")?.Value ?? "", ""))
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .ToList() ?? [];

        return new VmDocumentSettings(rootName, ns, "tns", attrs);
    }

    private static VmParam SimpleParam(ref int paramId, FormScreen screen, FormComponent component, string value, string? conditionValue = null)
    {
        var conditionSource = conditionValue ?? $"${component.Id}";
        return new VmParam(
            $"p{paramId++}",
            JoinName(screen.Header, component.Label),
            value,
            FilledCondition(conditionSource),
            $"Экран {screen.Id}; Компонент {component.Id} ({component.Type})",
            true);
    }

    private static List<VmParamSet> BuildApplicantParamSets(JsonElement root, List<FormScreen> screens, List<VmParam> parameters, ref int paramId, out HashSet<string> groupedParamIds)
    {
        groupedParamIds = new(StringComparer.OrdinalIgnoreCase);
        var question = screens.FirstOrDefault(screen => screen.Type.Equals("QUESTION", StringComparison.OrdinalIgnoreCase) && screen.Header.Contains("За кого пода", StringComparison.OrdinalIgnoreCase));
        var quiz = question?.Components.FirstOrDefault(component => component.Type.Equals("QuestionScr", StringComparison.OrdinalIgnoreCase));
        if (question is null || quiz is null) return [];

        var components = screens.SelectMany(screen => screen.Components).GroupBy(component => component.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var recipientScreens = screens.Where(screen => screen.Header.Contains("Укажите данные получателя услуги", StringComparison.OrdinalIgnoreCase)).Select(screen => screen.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<VmParamSet>();
        var setIndex = 1;

        foreach (var answer in ReadQuestionAnswers(root, quiz.Id))
        {
            var representative = answer.Label.Contains("друг", StringComparison.OrdinalIgnoreCase) || answer.Label.Contains("работаю", StringComparison.OrdinalIgnoreCase) || answer.Label.Equals("За организацию", StringComparison.OrdinalIgnoreCase) || answer.Label.Equals("За ИП", StringComparison.OrdinalIgnoreCase);
            var legal = answer.Label.Contains("организац", StringComparison.OrdinalIgnoreCase) || answer.Label.Contains("ИП", StringComparison.OrdinalIgnoreCase);
            var selected = parameters.Where(param => IsApplicantParam(root, param, components, recipientScreens, representative, legal)).ToList();
            if (selected.Count == 0) continue;

            foreach (var param in selected) groupedParamIds.Add(param.Id);
            var cloned = new List<VmParam>();
            foreach (var param in selected)
            {
                cloned.Add(param with { Id = $"p{paramId++}" });
            }
            result.Add(new VmParamSet($"set_applicant_{setIndex++}", "Applicant", "Сведения о заявителе", cloned, $"#if(${quiz.Id} && ${quiz.Id} == '{EscapeVelocity(answer.Value)}')", null));
        }

        return result;
    }

    private static bool IsApplicantParam(JsonElement root, VmParam param, Dictionary<string, FormComponent> components, HashSet<string> recipientScreens, bool representative, bool legal)
    {
        var description = param.Description ?? "";
        if (representative)
        {
            var screenMatch = Regex.Match(description, @"Экран ([^;]+)");
            return screenMatch.Success && recipientScreens.Contains(screenMatch.Groups[1].Value) && components.Values.Any(component => component.Type is "StringInput" or "TextArea" && DescriptionHasComponentId(description, component.Id));
        }

        foreach (var component in components.Values.Where(component => DescriptionHasComponentId(description, component.Id)))
        {
            if (!legal && component.Type.Equals("ConfirmPersonalUserData", StringComparison.OrdinalIgnoreCase)) return true;
            if (legal && component.Type.Equals("ConfirmLegalData", StringComparison.OrdinalIgnoreCase)) return true;
            if (component.Type is "ConfirmContact" or "ConfirmAddress") return IsApplicantSupplement(root, component.Id, legal);
        }
        return false;
    }

    private static bool IsApplicantSupplement(JsonElement root, string componentId, bool legal)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        if (component.ValueKind != JsonValueKind.Object || !component.TryGetProperty("attrs", out var attrs)) return !legal;
        var contactType = ReadString(attrs, "contactType");
        if (!string.IsNullOrWhiteSpace(contactType)) return legal ? contactType.StartsWith("legal", StringComparison.OrdinalIgnoreCase) : contactType.StartsWith("personal", StringComparison.OrdinalIgnoreCase);
        var addressType = ReadString(attrs, "addrType");
        return legal ? addressType?.Equals("legalAddress", StringComparison.OrdinalIgnoreCase) == true : addressType?.Equals("legalAddress", StringComparison.OrdinalIgnoreCase) != true;
    }
private static List<VmParam> ExpandLinkedValueParams(
        JsonElement root,
        List<FormScreen> screens,
        List<VmParam> parameters,
        ref int paramId)
    {
        var result = new List<VmParam>();
        foreach (var param in parameters)
        {
            result.AddRange(ExpandLinkedValueParam(root, screens, param, ref paramId, 0));
        }

        return result;
    }

    private static List<VmParam> ExpandLinkedValueParam(
        JsonElement root,
        List<FormScreen> screens,
        VmParam param,
        ref int paramId,
        int depth)
    {
        if (depth >= 10)
        {
            return [param];
        }

        var variableMatch = Regex.Match(param.Name, @"\$\{([^}]+)\}");
        if (!variableMatch.Success)
        {
            variableMatch = Regex.Match(param.Value, @"\$\{([^}]+)\}");
        }

        var screenMatch = Regex.Match(param.Description ?? "", @"Экран ([^;]+)");
        if (!variableMatch.Success || !screenMatch.Success)
        {
            return [param];
        }

        var screen = screens.FirstOrDefault(item =>
            item.Id.Equals(screenMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
        if (screen is null)
        {
            return [param];
        }

        var token = variableMatch.Value;
        var argument = variableMatch.Groups[1].Value;
        var component = screen.Components.FirstOrDefault(item =>
            DescriptionHasComponentId(param.Description, item.Id));

        List<(string Condition, string Text)> variants;
        if (screen.Header.Contains(token, StringComparison.Ordinal))
        {
            variants = ReadLinkedValueVariants(root, screen.Id, argument);
        }
        else if (component is not null && component.Label.Contains(token, StringComparison.Ordinal))
        {
            variants = ReadComponentLinkedValueVariants(root, component.Id, argument);
        }
        else
        {
            variants = component is null
                ? []
                : ReadComponentLinkedValueVariants(root, component.Id, argument);
            if (variants.Count == 0)
            {
                variants = ReadLinkedValueVariants(root, screen.Id, argument);
            }
        }

        if (variants.Count == 0)
        {
            return [param];
        }

        var result = new List<VmParam>();
        foreach (var variant in variants)
        {
            var expanded = param with
            {
                Id = $"p{paramId++}",
                Name = param.Name.Replace(token, variant.Text, StringComparison.Ordinal),
                Value = param.Value.Replace(token, variant.Text, StringComparison.Ordinal),
                Condition = CombineConditions(variant.Condition, param.Condition)
            };
            result.AddRange(ExpandLinkedValueParam(root, screens, expanded, ref paramId, depth + 1));
        }

        return result;
    }

    private static List<(string Condition, string Text)> ReadComponentLinkedValueVariants(
        JsonElement root,
        string componentId,
        string argument)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        return component.ValueKind == JsonValueKind.Object
            ? ReadLinkedValueVariants(component, argument)
            : [];
    }

    private static List<(string Condition, string Text)> ReadLinkedValueVariants(
        JsonElement root,
        string screenId,
        string argument)
    {
        if (!TryGetArray(root, "screens", out var screens))
        {
            return [];
        }

        foreach (var screen in screens.EnumerateArray())
        {
            if (string.Equals(ReadString(screen, "id"), screenId, StringComparison.OrdinalIgnoreCase))
            {
                return ReadLinkedValueVariants(screen, argument);
            }
        }

        return [];
    }

    private static List<(string Condition, string Text)> ReadLinkedValueVariants(
        JsonElement owner,
        string argument)
    {
        if (!TryGetArray(owner, "linkedValues", out var linkedValues))
        {
            return [];
        }

        foreach (var linkedValue in linkedValues.EnumerateArray())
        {
            if (linkedValue.ValueKind != JsonValueKind.Object ||
                !string.Equals(ReadString(linkedValue, "argument"), argument, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (linkedValue.TryGetProperty("jsonLogic", out var jsonLogic) &&
                jsonLogic.ValueKind == JsonValueKind.Object &&
                TryGetArray(jsonLogic, "if", out var ifArray))
            {
                var result = new List<(string Condition, string Text)>();
                var items = ifArray.EnumerateArray().ToList();
                for (var i = 0; i + 1 < items.Count; i += 2)
                {
                    var text = ReadScalarValue(items[i + 1]);
                    var condition = JsonLogicToVelocity(items[i]);
                    if (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(condition))
                    {
                        result.Add((condition, CleanLabel(text)));
                    }
                }

                if (result.Count > 0)
                {
                    return result;
                }
            }

            if (TryGetArray(linkedValue, "expressions", out var expressions))
            {
                var source = ReadString(linkedValue, "source");
                if (string.IsNullOrWhiteSpace(source))
                {
                    continue;
                }

                var result = new List<(string Condition, string Text)>();
                foreach (var expression in expressions.EnumerateArray())
                {
                    var when = ReadString(expression, "when");
                    var then = ReadString(expression, "then");
                    if (string.IsNullOrWhiteSpace(when) || string.IsNullOrWhiteSpace(then))
                    {
                        continue;
                    }

                    var operand = LinkedValueSourceToVelocity(source, ReadString(expression, "field"));
                    if (!string.IsNullOrWhiteSpace(operand))
                    {
                        result.Add(($"{operand} == '{EscapeVelocity(when)}'", CleanLabel(then)));
                    }
                }

                return result;
            }
        }

        return [];
    }

    private static string ReadScalarValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => ""
    };

    private static string LinkedValueSourceToVelocity(string source, string? field)
    {
        var value = source.Trim();
        if (value.StartsWith("answer.", StringComparison.OrdinalIgnoreCase))
        {
            value = value["answer.".Length..];
        }
        else if (value.StartsWith("protected.", StringComparison.OrdinalIgnoreCase))
        {
            value = value["protected.".Length..];
        }

        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0)
        {
            return "";
        }

        var variable = parts[0].TrimStart('$');
        parts.RemoveAt(0);
        if (parts.Count > 0 && parts[0].Equals("value", StringComparison.OrdinalIgnoreCase))
        {
            parts.RemoveAt(0);
        }
        if (!string.IsNullOrWhiteSpace(field))
        {
            parts.AddRange(field.Split('.', StringSplitOptions.RemoveEmptyEntries));
        }

        return $"${variable}{string.Concat(parts.Select(part => $"['{EscapeVelocity(part)}']"))}";
    }
    private static string ResolveLinkedText(JsonElement root, string screenId, string text)
    {
        return Regex.Replace(text, @"\$\{([^}]+)\}", match =>
        {
            var variants = ReadLinkedValueVariants(root, screenId, match.Groups[1].Value);
            return variants.FirstOrDefault().Text ?? match.Value;
        });
    }

    private static string JsonLogicToVelocity(JsonElement logic)
    {
        if (logic.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        foreach (var property in logic.EnumerateObject())
        {
            if (property.NameEquals("and") && property.Value.ValueKind == JsonValueKind.Array)
            {
                var parts = property.Value.EnumerateArray()
                    .Select(JsonLogicToVelocity)
                    .Where(part => !string.IsNullOrWhiteSpace(part));
                return string.Join(" && ", parts);
            }

            if (property.NameEquals("or") && property.Value.ValueKind == JsonValueKind.Array)
            {
                var parts = property.Value.EnumerateArray()
                    .Select(JsonLogicToVelocity)
                    .Where(part => !string.IsNullOrWhiteSpace(part));
                return string.Join(" || ", parts);
            }

            if ((property.NameEquals("==") || property.NameEquals("!=")) && property.Value.ValueKind == JsonValueKind.Array)
            {
                var items = property.Value.EnumerateArray().ToList();
                if (items.Count >= 2)
                {
                    return $"{JsonLogicOperandToVelocity(items[0])} {property.Name} {JsonLogicOperandToVelocity(items[1])}";
                }
            }
        }

        return "";
    }

    private static string JsonLogicOperandToVelocity(JsonElement operand)
    {
        if (operand.ValueKind == JsonValueKind.String)
        {
            var value = operand.GetString() ?? "";
            var protectedMatch = Regex.Match(value, @"^protected\.([A-Za-z_][A-Za-z0-9_]*)(?:\.(.+))?$");
            if (protectedMatch.Success)
            {
                var variable = protectedMatch.Groups[1].Value;
                var path = protectedMatch.Groups[2].Success ? protectedMatch.Groups[2].Value : "";
                return $"${variable}{string.Concat(path.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(part => $"['{part}']"))}";
            }
            var match = Regex.Match(value, @"^answer\.(c\d+)\.value(?:\.(.+))?$");
            if (match.Success)
            {
                var componentId = match.Groups[1].Value;
                var path = match.Groups[2].Success ? match.Groups[2].Value : "";
                if (string.IsNullOrWhiteSpace(path))
                {
                    return $"${componentId}";
                }

                return $"${componentId}{string.Concat(path.Split('.').Select(part => $"['{part}']"))}";
            }

            return $"'{EscapeVelocity(value)}'";
        }

        return operand.GetRawText();
    }

    private static string CombineConditions(string left, string? right)
    {
        var rightInner = IfInner(right);
        if (string.IsNullOrWhiteSpace(rightInner))
        {
            return $"#if({left})";
        }

        return $"#if({left} && {rightInner})";
    }

    private static string IfInner(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return "";
        }

        var match = Regex.Match(condition.Trim(), @"^#if\((.*)\)$");
        return match.Success ? match.Groups[1].Value : condition.Trim();
    }

    private static List<VmParam> BuildRepeatableParams(
        JsonElement root,
        List<FormScreen> screens,
        FormScreen ownerScreen,
        FormComponent component,
        string variable,
        ref int paramId)
    {
        var result = new List<VmParam>();
        result.AddRange(BuildScopedParams(root, ownerScreen, component, variable, ref paramId, includeContainerFallback: false));

        foreach (var cycledScreen in ReadCycledScreens(root, ownerScreen.Id, screens))
        {
            foreach (var nested in cycledScreen.Components.Where(c => !c.Ignored))
            {
                result.AddRange(BuildScopedParams(root, cycledScreen, nested, variable, ref paramId, includeContainerFallback: true));
            }
        }

        return result;
    }

    private static IEnumerable<FormScreen> ReadCycledScreens(JsonElement root, string screenId, List<FormScreen> screens)
    {
        if (!root.TryGetProperty("cycledScreenRules", out var rules) ||
            !rules.TryGetProperty(screenId, out var screenRules) ||
            screenRules.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var byId = screens.ToDictionary(screen => screen.Id, StringComparer.OrdinalIgnoreCase);
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in screenRules.EnumerateArray())
        {
            var nextDisplay = ReadString(rule, "nextDisplay");
            if (!string.IsNullOrWhiteSpace(nextDisplay) &&
                emitted.Add(nextDisplay) &&
                byId.TryGetValue(nextDisplay, out var screen))
            {
                yield return screen;
            }
        }
    }

    private static List<VmParam> BuildScopedParams(
        JsonElement root,
        FormScreen screen,
        FormComponent component,
        string variable,
        ref int paramId,
        bool includeContainerFallback)
    {
        var result = new List<VmParam>();
        var screenHeader = ResolveLinkedText(root, screen.Id, screen.Header);

        switch (component.Type)
        {
            case "StringInput":
            case "TextArea":
                var stringValue = $"${variable}['{component.Id}']";
                result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"{stringValue}.replace('&quot;','''')", stringValue));
                break;
            case "RadioInput":
                foreach (var option in ReadSupportedValues(root, component.Id))
                {
                    var radioValue = $"${variable}['{component.Id}']";
                    result.Add(new VmParam(
                        $"p{paramId++}",
                        JoinName(screenHeader, component.Label),
                        option.Label,
                        $"#if({radioValue} && {radioValue} == '{EscapeVelocity(option.Value)}')",
                        $"Repeatable RadioInput {screen.Id}; {component.Id}",
                        true));
                }
                break;
            case "QuestionScr":
                foreach (var answer in ReadQuestionAnswers(root, component.Id))
                {
                    result.Add(new VmParam(
                        $"p{paramId++}",
                        screenHeader,
                        answer.Label,
                        $"#if(${variable}['{component.Id}'] && ${variable}['{component.Id}'] == '{EscapeVelocity(answer.Value)}')",
                        $"Repeatable screen {screen.Id}; quiz answer {component.Id}",
                        true));
                }
                break;
            case "DropDown":
                result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"${variable}['{component.Id}']['text']", $"${variable}['{component.Id}']"));
                break;
            case "Lookup":
                result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"${variable}['{component.Id}']"));
                break;
            case "DateInput":
                result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"$dateTool.format('dd.MM.yyyy',$dateTool.toDate('yyyy-MM-dd',${variable}['{component.Id}']))"));
                break;
            case "AddressInput":
                result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"${variable}['{component.Id}']['fullAddress']", $"${variable}['{component.Id}']['fullAddress']"));
                break;
            case "ConfirmAddress":
                var addressValue = $"${variable}['{component.Id}']['address']['fullAddress']";
                result.Add(new VmParam(
                    $"p{paramId++}",
                    InferAddressName(root, component.Id),
                    addressValue,
                    FilledCondition(addressValue),
                    $"Repeatable address {screen.Id}; {component.Id}",
                    true));
                break;
            case "DocInput":
                foreach (var field in component.Fields)
                {
                    var value = $"${variable}['{component.Id}']['{field.FieldName}']";
                    result.Add(new VmParam($"p{paramId++}", JoinName(screenHeader, component.Label, field.Label), value, FilledCondition(value), $"Repeatable document field {screen.Id}; {component.Id}.{field.FieldName}", true));
                }
                break;
            case "ConfirmPersonalUserData":
                foreach (var field in PersonalDataFields())
                {
                    var value = $"${variable}['{component.Id}']['storedValues']['{field.Key}']";
                    result.Add(new VmParam($"p{paramId++}", field.Label, value, FilledCondition(value), $"Repeatable personal data {screen.Id}; {component.Id}.{field.Key}", true));
                }
                break;
            case "ConfirmLegalData":
                foreach (var field in LegalDataFields(screenHeader))
                {
                    var conditionValue = $"${variable}['{component.Id}']['storedValues']['{field.Key}']";
                    var value = field.Key == "fullName" ? $"{conditionValue}.replace('&quot;','''')" : conditionValue;
                    result.Add(new VmParam($"p{paramId++}", field.Label, value, FilledCondition(conditionValue), $"Repeatable legal data {screen.Id}; {component.Id}.{field.Key}", true));
                }
                break;            case "ConfirmChildData":
                foreach (var field in ChildDataFields())
                {
                    var value = $"${variable}['{component.Id}']['storedValues']['{field.Key}']";
                    result.Add(new VmParam($"p{paramId++}", field.Label, value, FilledCondition(value), $"Repeatable child data {screen.Id}; {component.Id}.{field.Key}", true));
                }
                break;
            case "RepeatableFields":
            case "ChildrenList":
                if (component.Fields.Count > 0)
                {
                    foreach (var field in component.Fields)
                    {
                        var value = $"${variable}['{field.FieldName}']";
                        result.Add(new VmParam($"p{paramId++}", JoinName(component.Label, field.Label), value, FilledCondition(value), $"Repeatable component field {component.Id}.{field.FieldName}", true));
                    }
                }
                else if (includeContainerFallback)
                {
                    result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"${variable}['{component.Id}']"));
                }
                break;
            default:
                if (component.Fields.Count > 0)
                {
                    foreach (var field in component.Fields)
                    {
                        var value = $"${variable}['{component.Id}']['{field.FieldName}']";
                        result.Add(new VmParam($"p{paramId++}", JoinName(screenHeader, component.Label, field.Label), value, FilledCondition(value), $"Repeatable field {screen.Id}; {component.Id}.{field.FieldName}", true));
                    }
                }
                else if (includeContainerFallback)
                {
                    result.Add(ScopedParam(ref paramId, screenHeader, screen, component, variable, $"${variable}['{component.Id}']"));
                }
                break;
        }

        return result;
    }

    private static VmParam ScopedParam(ref int paramId, string screenHeader, FormScreen screen, FormComponent component, string variable, string value, string? conditionValue = null)
    {
        var conditionSource = conditionValue ?? value;
        return new VmParam(
            $"p{paramId++}",
            JoinName(screenHeader, component.Label),
            value,
            FilledCondition(conditionSource),
            $"Repeatable component {screen.Id}; {component.Id} ({component.Type})",
            true);
    }

    private static List<VmParam> BuildRepeatableParams(FormComponent component, string variable, ref int paramId)
    {
        if (component.Fields.Count == 0)
        {
            var value = $"${variable}['{component.Id}']";
            return
            [
                new VmParam($"p{paramId++}", component.Label, value, FilledCondition(value), $"Повторяемый компонент {component.Id}", true)
            ];
        }

        var result = new List<VmParam>();
        foreach (var field in component.Fields)
        {
            var value = $"${variable}['{field.FieldName}']";
            result.Add(new VmParam(
                $"p{paramId++}",
                JoinName(component.Label, field.Label),
                value,
                FilledCondition(value),
                $"Поле повторяемого компонента {component.Id}.{field.FieldName}",
                true));
        }

        return result;
    }

    private static bool DescriptionHasComponentId(string? description, string componentId) =>
        !string.IsNullOrWhiteSpace(description) &&
        Regex.IsMatch(description, $@"(?<![A-Za-z0-9]){Regex.Escape(componentId)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);

    private static bool IsComponentHidden(JsonElement component) =>
        component.ValueKind == JsonValueKind.Object &&
        component.TryGetProperty("attrs", out var attrs) &&
        ReadBool(attrs, "hidden");

    private static IEnumerable<(string Key, string Label)> LegalDataFields(string screenHeader)
    {
        var isBusiness = screenHeader.Contains("ИП", StringComparison.OrdinalIgnoreCase);
        var prefix = isBusiness ? "Подтверждение персональных данных ИП" : "Подтверждение данных организации";
        yield return ("fullName", $"{prefix}. {(isBusiness ? "Наименование ИП" : "Полное наименование организации")}");
        yield return ("inn", $"{prefix}. ИНН");
        yield return ("ogrn", $"{prefix}. ОГРН");
    }
    private static IEnumerable<(string Key, string Label)> PersonalDataFields()
    {
        yield return ("lastName", "Фамилия");
        yield return ("firstName", "Имя");
        yield return ("middleName", "Отчество");
        yield return ("birthDate", "Дата рождения");
        yield return ("snils", "СНИЛС");
        yield return ("rfPasportSeries", "Серия паспорта");
        yield return ("rfPasportNumber", "Номер паспорта");
        yield return ("rfPasportIssueDate", "Дата выдачи паспорта");
        yield return ("rfPasportIssuedBy", "Кем выдан паспорт");
        yield return ("rfPasportIssuedByIdFormatted", "Код подразделения");
    }

    private static IEnumerable<(string Key, string Label)> ChildDataFields()
    {
        yield return ("lastName", "Подтверждение данных ребенка. Фамилия");
        yield return ("firstName", "Подтверждение данных ребенка. Имя");
        yield return ("middleName", "Подтверждение данных ребенка. Отчество");
        yield return ("birthDate", "Подтверждение данных ребенка. Дата рождения");
        yield return ("snils", "Подтверждение данных ребенка. СНИЛС");
        yield return ("rfBirthCertificateSeries", "Подтверждение данных ребенка. Серия свидетельства");
        yield return ("rfBirthCertificateNumber", "Подтверждение данных ребенка. Номер свидетельства");
        yield return ("rfBirthCertificateIssueDate", "Подтверждение данных ребенка. Дата выдачи свидетельства");
        yield return ("rfBirthCertificateIssuedBy", "Подтверждение данных ребенка. Кем выдано свидетельство");
        yield return ("rfBirthCertificateActNumber", "Подтверждение данных ребенка. Актовая запись");
        yield return ("actDate", "Подтверждение данных ребенка. Дата актовой записи");
    }

    private static string InferAddressName(JsonElement root, string componentId)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        if (component.ValueKind == JsonValueKind.Object &&
            component.TryGetProperty("attrs", out var attrs))
        {
            return ReadString(attrs, "addrType") switch
            {
                "permanentRegistry" => "Адрес постоянной регистрации",
                "tempAddress" => "Адрес временной регистрации",
                "legalAddress" => "Юридический адрес",
                _ => "Адрес"
            };
        }

        return "Адрес";
    }
    private static string InferContactName(JsonElement root, string componentId)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        if (component.ValueKind != JsonValueKind.Undefined &&
            component.TryGetProperty("attrs", out var attrs))
        {
            var type = ReadString(attrs, "contactType");
            return type?.ToLowerInvariant() switch
            {
                "personalphone" => "Номер телефона",
                "legalphone" => "Номер телефона ИП/организации",
                "personalemail" => "Электронная почта",
                "legalemail" => "Электронная почта ИП/организации",
                _ => "Контактные данные"
            };
        }

        return "Контактные данные";
    }

    private static List<(string UploadId, string Title, string Condition)> ReadFileUploads(JsonElement root, string componentId)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        if (component.ValueKind != JsonValueKind.Object ||
            !component.TryGetProperty("attrs", out var attrs) ||
            !TryGetArray(attrs, "uploads", out var uploads))
        {
            return [];
        }

        var result = new List<(string UploadId, string Title, string Condition)>();
        foreach (var upload in uploads.EnumerateArray().Where(upload => upload.ValueKind == JsonValueKind.Object))
        {
            var uploadId = ReadString(upload, "uploadId") ?? "";
            if (string.IsNullOrWhiteSpace(uploadId))
            {
                continue;
            }

            var title = ReadString(upload, "title") ?? "";
            foreach (var variant in ExpandLinkedTextVariants(component, title, 0))
            {
                result.Add((
                    uploadId,
                    string.IsNullOrWhiteSpace(variant.Text) ? $"Документ {uploadId}" : variant.Text,
                    variant.Condition));
            }
        }

        return result;
    }

    private static List<(string Condition, string Text)> ExpandLinkedTextVariants(
        JsonElement owner,
        string text,
        int depth)
    {
        if (depth >= 10)
        {
            return [("", CleanLabel(text))];
        }

        var match = Regex.Match(text, @"\$\{([^}]+)\}");
        if (!match.Success)
        {
            return [("", CleanLabel(text))];
        }

        var variants = ReadLinkedValueVariants(owner, match.Groups[1].Value);
        if (variants.Count == 0)
        {
            return [("", CleanLabel(text))];
        }

        var result = new List<(string Condition, string Text)>();
        foreach (var variant in variants)
        {
            var nested = ExpandLinkedTextVariants(
                owner,
                text.Replace(match.Value, variant.Text, StringComparison.Ordinal),
                depth + 1);
            foreach (var item in nested)
            {
                var condition = string.IsNullOrWhiteSpace(item.Condition)
                    ? variant.Condition
                    : $"({variant.Condition}) && ({item.Condition})";
                result.Add((condition, item.Text));
            }
        }

        return result;
    }
    private static List<(string Label, string Value)> ReadSupportedValues(JsonElement root, string componentId)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        if (component.ValueKind != JsonValueKind.Object ||
            !component.TryGetProperty("attrs", out var attrs) ||
            !TryGetArray(attrs, "supportedValues", out var values))
        {
            return [];
        }

        return values.EnumerateArray()
            .Select(value => (CleanLabel(ReadString(value, "label") ?? ""), ReadString(value, "value") ?? ""))
            .Where(value => !string.IsNullOrWhiteSpace(value.Item1) || !string.IsNullOrWhiteSpace(value.Item2))
            .ToList();
    }
    private static List<(string Label, string Value)> ReadQuestionAnswers(JsonElement root, string componentId)
    {
        var component = ReadComponents(root).GetValueOrDefault(componentId);
        if (component.ValueKind == JsonValueKind.Undefined ||
            !component.TryGetProperty("attrs", out var attrs) ||
            !TryGetArray(attrs, "answers", out var answers))
        {
            return [];
        }

        return answers.EnumerateArray()
            .Select(a => (CleanLabel(ReadString(a, "label") ?? ""), ReadString(a, "value") ?? ""))
            .Where(a => !string.IsNullOrWhiteSpace(a.Item1) || !string.IsNullOrWhiteSpace(a.Item2))
            .ToList();
    }

    private static List<MappingItem> BuildMappings(List<FormScreen> screens, XsdTree xsd, VmDraft draft)
    {
        var xsdIndex = FlattenXsd(xsd.Nodes).ToList();
        var result = new List<MappingItem>();

        foreach (var component in screens.SelectMany(s => s.Components).Where(c => !c.Ignored))
        {
            var haystack = Normalize(component.Label + " " + component.Id + " " + component.Type);
            var match = xsdIndex
                .Select(x => new { Xsd = x, Score = Score(haystack, Normalize(x.Path + " " + x.Node.Name)) })
                .OrderByDescending(x => x.Score)
                .FirstOrDefault();

            var processed = draft.Params.Any(p => DescriptionHasComponentId(p.Description, component.Id)) ||
                            draft.ParamSets.Any(s =>
                                s.Condition?.Contains($"${component.Id}", StringComparison.OrdinalIgnoreCase) == true ||
                                s.Params.Any(p => DescriptionHasComponentId(p.Description, component.Id)));
            result.Add(new MappingItem(
                component.Id,
                component.Label.Length > 0 ? component.Label : component.Type,
                component.Type,
                match?.Score > 0 ? match.Xsd.Path : null,
                processed));
        }

        return result.OrderByDescending(m => m.Processed).ThenBy(m => m.FormId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<(XsdNode Node, string Path)> FlattenXsd(IEnumerable<XsdNode> nodes, string prefix = "")
    {
        foreach (var node in nodes)
        {
            var path = string.IsNullOrWhiteSpace(prefix) ? node.Name : $"{prefix}/{node.Name}";
            yield return (node, path);
            foreach (var child in FlattenXsd(node.Children, path))
            {
                yield return child;
            }
        }
    }

    private static int Score(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return 0;
        }

        return a.Split(' ', StringSplitOptions.RemoveEmptyEntries).Intersect(
            b.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase).Count();
    }

    private static string Normalize(string value) =>
        Regex.Replace(value.ToLowerInvariant(), "[^a-zа-я0-9]+", " ").Trim();

    private static bool TryGetArray(JsonElement element, string property, out JsonElement array)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(property, out array) &&
            array.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        array = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static bool ReadBool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        (value.ValueKind == JsonValueKind.True ||
         value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed) && parsed);

    private static string? ReadFirstScalar(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    return item.ToString();
                }
            }

            return null;
        }

        return ReadString(element, property);
    }

    private static string? InferServiceCode(JsonElement root)
    {
        return Regex.Matches(root.GetRawText(), @"\b\d{8}\b")
            .Select(match => match.Value)
            .GroupBy(value => value)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key)
            .FirstOrDefault();
    }

    private static string CleanLabel(string value)
    {
        var noHtml = Regex.Replace(value, "<.*?>", " ");
        return Regex.Replace(noHtml, @"\s+", " ").Trim();
    }

    private static string JoinName(params string?[] parts) =>
        string.Join(". ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    private static string FilledCondition(string value) =>
        $"#if({value} && {value} != '' && {value} != $null)";

    private static string EscapeVelocity(string value) => value.Replace("'", "\\'");
}

public sealed class VmGenerator
{
    public string Generate(GenerateVmRequest request)
    {
        var sb = new StringBuilder();
        var settings = request.Settings ?? new VmDocumentSettings("Request", "urn://epgu/vm-template", "tns", []);
        var prefix = string.IsNullOrWhiteSpace(settings.Prefix) ? "tns" : settings.Prefix;
        var rootName = string.IsNullOrWhiteSpace(settings.RootElement) ? "Request" : settings.RootElement;
        var qualifiedRoot = Qualify(rootName, "");
        var qualifiedChildPrefix = prefix;

        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine(BuildOpenRootTag(qualifiedRoot, settings, prefix));

        foreach (var field in request.ServiceFields)
        {
            if (field.Name.Equals("UserType", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            WriteElement(sb, field.Name, field.Value, 2, qualifiedChildPrefix);

            if (field.Name.Equals("srguServicePassportName", StringComparison.OrdinalIgnoreCase))
            {
                WriteUserType(sb, 2, qualifiedChildPrefix);
            }
        }

        if (!request.ServiceFields.Any(f => f.Name.Equals("srguServicePassportName", StringComparison.OrdinalIgnoreCase)))
        {
            WriteUserType(sb, 2, qualifiedChildPrefix);
        }

        sb.AppendLine($"  <{Qualify("Params", qualifiedChildPrefix)}>");
        var paramsById = request.Params.Where(param => param.Processed)
            .ToDictionary(param => param.Id, StringComparer.OrdinalIgnoreCase);
        var setsById = request.ParamSets.Where(set => set.Processed)
            .ToDictionary(set => set.Id, StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in request.BlockOrder ?? [])
        {
            if (!written.Add(id))
            {
                continue;
            }

            if (paramsById.TryGetValue(id, out var param))
            {
                WriteParam(sb, param, 4, qualifiedChildPrefix);
            }
            else if (setsById.TryGetValue(id, out var set))
            {
                WriteParamSet(sb, set, 4, qualifiedChildPrefix);
            }
        }

        foreach (var param in request.Params.Where(param => param.Processed && written.Add(param.Id)))
        {
            WriteParam(sb, param, 4, qualifiedChildPrefix);
        }

        foreach (var set in request.ParamSets.Where(set => set.Processed && written.Add(set.Id)))
        {
            WriteParamSet(sb, set, 4, qualifiedChildPrefix);
        }

        sb.AppendLine($"  </{Qualify("Params", qualifiedChildPrefix)}>");
        sb.AppendLine($"</{qualifiedRoot}>");
        return sb.ToString();
    }

    private static string BuildOpenRootTag(string qualifiedRoot, VmDocumentSettings settings, string prefix)
    {
        var attributes = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.Namespace))
        {
            attributes.Add($"xmlns:{prefix}=\"{EscapeXml(settings.Namespace)}\"");
            attributes.Add($"xmlns=\"{EscapeXml(settings.Namespace)}\"");
        }

        foreach (var attr in settings.RootAttributes.Where(a => !string.IsNullOrWhiteSpace(a.Name)))
        {
            attributes.Add($"{attr.Name}=\"{EscapeXml(attr.Value)}\"");
        }

        return attributes.Count == 0
            ? $"<{qualifiedRoot}>"
            : $"<{qualifiedRoot} {string.Join(" ", attributes)}>";
    }

    private static void WriteUserType(StringBuilder sb, int indent, string prefix)
    {
        var pad = new string(' ', indent);
        var name = Qualify("UserType", prefix);
        sb.AppendLine($"{pad}#if ($orgType && $orgType != '')");
        sb.AppendLine($"{pad}  #if ($orgType == 'LEGAL')");
        sb.AppendLine($"{pad}    <{name}>UL</{name}>");
        sb.AppendLine($"{pad}  #elseif ($orgType == 'BUSINESS')");
        sb.AppendLine($"{pad}    <{name}>IP</{name}>");
        sb.AppendLine($"{pad}  #else");
        sb.AppendLine($"{pad}    <{name}>OGV</{name}>");
        sb.AppendLine($"{pad}  #end");
        sb.AppendLine($"{pad}#else");
        sb.AppendLine($"{pad}  <{name}>FL</{name}>");
        sb.AppendLine($"{pad}#end");
    }

    private static void WriteParamSet(StringBuilder sb, VmParamSet set, int indent, string prefix)
    {
        var pad = new string(' ', indent);
        if (!string.IsNullOrWhiteSpace(set.Condition))
        {
            sb.AppendLine($"{pad}{set.Condition}");
        }

        if (!string.IsNullOrWhiteSpace(set.Loop))
        {
            foreach (var line in set.Loop.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                sb.AppendLine($"{pad}{line}");
            }
        }

        sb.AppendLine($"{pad}<{Qualify("ParamSet", prefix)} name=\"{EscapeXml(set.Name)}\" value=\"{EscapeXml(set.Value)}\">");

        string[] innerLoops = string.IsNullOrWhiteSpace(set.InnerLoop)
            ? []
            : set.InnerLoop.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var contentIndent = indent + 2;
        foreach (var line in innerLoops)
        {
            sb.AppendLine($"{new string(' ', contentIndent)}{line}");
            contentIndent += 2;
        }

        foreach (var param in set.Params.Where(p => p.Processed))
        {
            WriteParam(sb, param, contentIndent, prefix);
        }

        for (var i = innerLoops.Length - 1; i >= 0; i--)
        {
            contentIndent -= 2;
            sb.AppendLine($"{new string(' ', contentIndent)}#end");
        }

        sb.AppendLine($"{pad}</{Qualify("ParamSet", prefix)}>");

        if (!string.IsNullOrWhiteSpace(set.Loop))
        {
            var loopEnds = set.Loop.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(line => line.TrimStart().StartsWith("#foreach", StringComparison.Ordinal));
            for (var i = 0; i < loopEnds; i++)
            {
                sb.AppendLine($"{pad}#end");
            }
        }

        if (!string.IsNullOrWhiteSpace(set.Condition))
        {
            sb.AppendLine($"{pad}#end");
        }
    }

    private static void WriteParam(StringBuilder sb, VmParam param, int indent, string prefix)
    {
        var pad = new string(' ', indent);
        if (!string.IsNullOrWhiteSpace(param.Condition))
        {
            sb.AppendLine($"{pad}{param.Condition}");
        }

        sb.AppendLine($"{pad}<{Qualify("Param", prefix)}>");
        sb.AppendLine($"{pad}  <{Qualify("name", prefix)}>{EscapeXml(param.Name)}</{Qualify("name", prefix)}>");
        sb.AppendLine($"{pad}  <{Qualify("value", prefix)}>{param.Value}</{Qualify("value", prefix)}>");
        sb.AppendLine($"{pad}</{Qualify("Param", prefix)}>");

        if (!string.IsNullOrWhiteSpace(param.Condition))
        {
            sb.AppendLine($"{pad}#end");
        }
    }

    private static void WriteElement(StringBuilder sb, string name, string value, int indent, string prefix)
    {
        var pad = new string(' ', indent);
        sb.AppendLine($"{pad}<{Qualify(name, prefix)}>{EscapeTemplateValue(value)}</{Qualify(name, prefix)}>");
    }

    private static string Qualify(string localName, string prefix) =>
        string.IsNullOrWhiteSpace(prefix) ? localName : $"{prefix}:{localName}";

    private static string EscapeTemplateValue(string value) =>
        value.Contains('$') || value.Contains('#') ? value : EscapeXml(value);

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;");
}
