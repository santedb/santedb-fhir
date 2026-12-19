/*
 * Copyright (C) 2021 - 2026, SanteSuite Inc. and the SanteSuite Contributors (See NOTICE.md for full copyright notices)
 * Copyright (C) 2019 - 2021, Fyfe Software Inc. and the SanteSuite Contributors
 * Portions Copyright (C) 2015-2018 Mohawk College of Applied Arts and Technology
 * 
 * Licensed under the Apache License, Version 2.0 (the "License"); you 
 * may not use this file except in compliance with the License. You may 
 * obtain a copy of the License at 
 * 
 * http://www.apache.org/licenses/LICENSE-2.0 
 * 
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS, WITHOUT
 * WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied. See the 
 * License for the specific language governing permissions and limitations under 
 * the License.
 * 
 * User: fyfej
 * Date: 2023-6-21
 */
using DocumentFormat.OpenXml.Drawing.Diagrams;
using DocumentFormat.OpenXml.Spreadsheet;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Utility;
using SanteDB.Core;
using SanteDB.Core.Diagnostics;
using SanteDB.Core.i18n;
using SanteDB.Core.Model.Map;
using SanteDB.Core.Model.Query;
using SanteDB.Core.Model.Serialization;
using SanteDB.Core.Services;
using SanteDB.Messaging.FHIR.Configuration;
using SanteDB.Messaging.FHIR.Exceptions;
using SanteDB.Messaging.FHIR.Handlers;
using SanteDB.Messaging.FHIR.Resources;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using static Hl7.Fhir.Model.CapabilityStatement;

namespace SanteDB.Messaging.FHIR.Util
{

    /// <summary>
    /// A class which is responsible for translating a series of Query Parmaeters to a LINQ expression
    /// to be passed to the persistence layer
    /// </summary>
    public class QueryRewriter
    {
        private static Tracer s_tracer = new Tracer(FhirConstants.TraceSourceName);

        // The query parameter map
        private static QueryParameterMap s_map;

        // Default
        private static QueryParameterType s_default;

        private static readonly string[] s_totalValues = { "none", "estimate", "accurate" };

        private static readonly Regex s_parmExtract = new Regex(@"^(?:\<=?|\>=?|\!|\~)?(.*)$", RegexOptions.Compiled);

        /// <summary>
        /// Default parameters
        /// </summary>
        private static List<SearchParamComponent> s_defaultParameters = new List<SearchParamComponent>()
            {
                new SearchParamComponent() { Name = "_count", Type = SearchParamType.Number },
                new SearchParamComponent() { Name = "_lastUpdated", Type = SearchParamType.Date },
                new SearchParamComponent() { Name = "_format", Type = SearchParamType.Token },
                new SearchParamComponent() { Name = "_offset", Type = SearchParamType.Number },
                new SearchParamComponent() { Name = "_page", Type = SearchParamType.Number },
                new SearchParamComponent() { Name = "_stateid", Type = SearchParamType.Token },
                new SearchParamComponent() { Name = "_id", Type = SearchParamType.Token },
                new SearchParamComponent() { Name = "_pretty", Type = SearchParamType.Token },
                new SearchParamComponent() { Name = "_summary", Type = SearchParamType.Token },
                new SearchParamComponent() { Name = "_total", Type = SearchParamType.Token }
            };

        private static Dictionary<QueryParameterRewriteType, Func<string, bool>> s_paramValidators = new Dictionary<QueryParameterRewriteType, Func<string, bool>>()
        {
            { QueryParameterRewriteType.Date, (o) => DateTimeOffset.TryParseExact(o, new string[] { "yyyy","yyyy-MM", "yyyy-MM-dd", "o" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) },
            { QueryParameterRewriteType.Int, (o) => Decimal.TryParse(o, out _) },
            { QueryParameterRewriteType.Quantity, (o) =>
                {
                    var ncomps = o.Split('|');
                    return ncomps.Length <= 3 && Decimal.TryParse(ncomps[0], out _);
                }
            },
            { QueryParameterRewriteType.Identifier, (o) => o.Split('|').Length <= 2 },
            { QueryParameterRewriteType.Concept, (o) => {
                    var ncomps = o.Split('|');
                    return ncomps.Length <= 2 &&
                        (ncomps.Length == 1 ||
                        ncomps[0] .StartsWith("http") || ncomps[0].StartsWith("urn:"));
                }
            },
            { QueryParameterRewriteType.Tag, (o) => o.Split('|').Length <= 2 }
        };

        // Configuration
        private static readonly FhirServiceConfigurationSection s_configuration;

        /// <summary>
        /// Static CTOR
        /// </summary>
        static QueryRewriter()
        {
            OpenMapping(typeof(QueryRewriter).Assembly.GetManifestResourceStream("SanteDB.Messaging.FHIR.DefaultParameterMap.xml"));
            var externMap = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "FhirParameterMap.xml");

            if (File.Exists(externMap))
            {
                using (var s = File.OpenRead(externMap))
                {
                    OpenMapping(s);
                }
            }

            // Get the configuration
            s_configuration = ApplicationServiceContext.Current.GetService<IConfigurationManager>().GetSection<FhirServiceConfigurationSection>();
        }

        /// <summary>
        /// Open a query mapping
        /// </summary>
        private static void OpenMapping(Stream stream)
        {
            XmlSerializer xsz = XmlModelSerializerFactory.Current.CreateSerializer(typeof(QueryParameterMap));

            if (s_map == null)
            {
                s_map = xsz.Deserialize(stream) as QueryParameterMap;
            }
            else
            {
                // Merge
                var map = xsz.Deserialize(stream) as QueryParameterMap;
                s_map.Merge(map);
            }

            s_default = s_map.Map.FirstOrDefault(o => !o.ResourceSpecified);
        }

        /// <summary>
        /// Get a list of search parameters
        /// </summary>
        public static IEnumerable<SearchParamComponent> GetSearchParams<TFhirResource, TModelType>()
        {

            var resourceType = typeof(TFhirResource).GetResourceType();
            var map = s_map.Map.FirstOrDefault(o => resourceType.HasValue ? resourceType.Value == o.Resource : !o.ResourceSpecified);

            if (map == null)
            {
                return s_defaultParameters;
            }
            else
            {
                return map.Map.Select(o => new SearchParamComponent()
                {
                    Name = o.FhirQuery,
                    Type = MapFhirParameterType(typeof(TModelType), o.FhirType, o.ModelQuery),
                    Documentation = new Markdown(o.Description),
                    Definition = $"/SearchParameter/{map.Resource}-{o.FhirQuery}"
                }).Union(s_defaultParameters);
            }
        }

        /// <summary>
        /// Get all configured search parameters
        /// </summary>
        /// <returns></returns>
        internal static IEnumerable<SearchParamComponent> GetAllSearchParams()
        {
            return s_map.Map.SelectMany(o =>
                o.Map.Where(w => !w.FhirQuery.StartsWith("_")).Select(m => new SearchParamComponent()
                {

                    Name = m.FhirQuery,
                    Type = MapFhirParameterType(FhirResourceHandlerUtil.GetMappersFor(o.Resource).FirstOrDefault()?.CanonicalType, m.FhirType, m.ModelQuery),
                    Documentation = new Markdown(m.Description),
                    Definition = $"{o.Resource}-{m.FhirQuery}"
                }));
        }


        /// <summary>
        /// Add search parameters
        /// </summary>
        public static void AddSearchParam<TFhirResource>(String fhirQueryParameter, String hdsiQueryParmeter, QueryParameterRewriteType type)
        {
            var resourceType = typeof(TFhirResource).GetResourceType();
            var mapConfig = s_map.Map.FirstOrDefault(o => resourceType.HasValue ? resourceType.Value == o.Resource : !o.ResourceSpecified);
            if (mapConfig == null)
            {
                mapConfig = new QueryParameterType() { Resource = resourceType.Value, ResourceSpecified = resourceType.HasValue };
                s_map.Map.Add(mapConfig);
            }

            // parm config
            var parmConfig = mapConfig.Map.FirstOrDefault(o => o.FhirQuery == fhirQueryParameter);
            if (parmConfig == null)
            {
                parmConfig = new QueryParameterMapProperty()
                {
                    FhirQuery = fhirQueryParameter,
                    ModelQuery = hdsiQueryParmeter,
                    FhirType = type
                };
            }
            else
            {
                parmConfig.ModelQuery = hdsiQueryParmeter;
                parmConfig.FhirType = type;
            }
            mapConfig.Map.Add(parmConfig);
        }

        /// <summary>
        /// Merge parameter configuration
        /// </summary>
        public static void MergeParamConfig(QueryParameterMap newMap)
        {
            s_map.Merge(newMap);
        }

        /// <summary>
        /// Remove the parameter configuration
        /// </summary>
        public static void RemoveParamConfig<TFhirResource>(String fhirQuery)
        {
            var resourceType = typeof(TFhirResource).GetResourceType();
            var mapConfig = s_map.Map.FirstOrDefault(o => resourceType.HasValue ? resourceType.Value == o.Resource : !o.ResourceSpecified);
            if (mapConfig == null)
            {
                mapConfig.Map.RemoveAll(o => o.FhirQuery == fhirQuery);
            }
        }
        /// <summary>
        /// Map FHIR parameter type
        /// </summary>
        private static SearchParamType MapFhirParameterType(Type modelType, QueryParameterRewriteType type, string definition)
        {
            switch (type)
            {
                case QueryParameterRewriteType.Concept:
                case QueryParameterRewriteType.Identifier:
                case QueryParameterRewriteType.Token:
                    return SearchParamType.Token;
                case QueryParameterRewriteType.Reference:
                    return SearchParamType.Reference;
                case QueryParameterRewriteType.Indicator:
                    return SearchParamType.Token;
                default:
                    try
                    {


                        switch (GetQueryType(modelType, definition).StripNullable().Name)
                        {
                            case "String":
                                return SearchParamType.String;
                            case "Uri":
                                return SearchParamType.Uri;
                            case "Int32":
                            case "Int64":
                            case "Int16":
                            case "Double":
                            case "Decimal":
                            case "Float":
                                return SearchParamType.Number;
                            case "DateTime":
                            case "DateTimeOffset":
                                return SearchParamType.Date;
                            default:
                                return SearchParamType.Composite;
                        }
                    }
                    catch
                    {
                        return SearchParamType.String;
                    }
            }
        }

        /// <summary>
        /// Follows the specified query definition and determines the type
        /// </summary>
        private static Type GetQueryType(Type scopeType, string definition)
        {
            var pathParts = definition.Split('.');
            foreach (var path in pathParts)
            {
                // Get actual path
                var vPath = path;
                if (vPath.Contains("["))
                {
                    vPath = vPath.Substring(0, vPath.IndexOf("["));
                }
                else if (vPath.Contains("@"))
                {
                    vPath = vPath.Substring(0, vPath.IndexOf("@"));
                }

                if (path.Contains("@")) // cast? 
                {
                    var cast = path.Substring(path.IndexOf("@") + 1);
                    scopeType = typeof(QueryExpressionParser).Assembly.GetExportedTypesSafe().FirstOrDefault(o => o.GetCustomAttribute<XmlTypeAttribute>()?.TypeName == cast);
                }
                else
                {
                    var property = scopeType.GetQueryProperty(vPath, true);
                    if (property == null)
                    {
                        return scopeType;
                    }

                    scopeType = property.PropertyType.StripGeneric();
                }
            }
            return scopeType;
        }

        /// <summary>
        /// Re-writes the FHIR query parameter to HDSI query parameter format
        /// </summary>
        /// <returns></returns>
        public static FhirQuery RewriteFhirQuery(Type fhirType, Type modelType, NameValueCollection fhirQuery, out NameValueCollection hdsiQuery)
        {

            // Try parse
            if (fhirQuery == null)
            {
                throw new ArgumentNullException(nameof(fhirQuery));
            }

            // Count and offset parameters
            int count = 0, offset = 0, page = 0;
            if (!Int32.TryParse(fhirQuery["_count"] ?? "25", out count))
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, String.Format(FhirErrorMessages.InvalidQueryParameterFormat, "_count", fhirQuery["_count"]));
            }

            if (!Int32.TryParse(fhirQuery["_offset"] ?? "0", out offset))
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, String.Format(FhirErrorMessages.InvalidQueryParameterFormat, "_offset", fhirQuery["_offset"]));
            }

            if (Int32.TryParse(fhirQuery["_page"] ?? "0", out page))
            {
                offset = page * count;
            }
            else
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, String.Format(FhirErrorMessages.InvalidQueryParameterFormat, "_page", fhirQuery["_page"]));
            }

            if (!String.IsNullOrEmpty(fhirQuery["_lastUpdated"]) && !DateTimeOffset.TryParse(fhirQuery["_lastUpdated"], out _))
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, String.Format(FhirErrorMessages.InvalidQueryParameterFormat, "_lastUpdated", fhirQuery["_lastUpdated"]));
            }

            Guid queryId = Guid.Empty;
            if (fhirQuery["_stateid"] != null)
            {
                if (!Guid.TryParse(fhirQuery["_stateid"], out queryId))
                {
                    throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, String.Format(FhirErrorMessages.InvalidQueryParameterFormat, "_stateid", fhirQuery["_stateid"]));
                }
            }
            else if (fhirQuery["_total"] == "accurate") // to get an accurate total we have to persist query state
            {
                queryId = Guid.NewGuid();
            }
            else
            {
                queryId = Guid.Empty;
            }

            // Validate the _lastUpdated behavior

            // Validate _summary behavior 
            if (!String.IsNullOrEmpty(fhirQuery["_summary"]) && !EnumUtility.ParseLiteral<SummaryType>(fhirQuery["_summary"], true).HasValue)
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, FhirErrorMessages.InvalidSummaryParameterValue);
            }
            // Validate _total behavior
            if (!String.IsNullOrEmpty(fhirQuery["_total"]) && !s_totalValues.Contains(fhirQuery["_total"]))
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, FhirErrorMessages.InvalidTotalParameterValue);
            }

            // Return new query
            FhirQuery retVal = new FhirQuery()
            {
                ActualParameters = new System.Collections.Specialized.NameValueCollection(),
                Quantity = count,
                Start = offset,
                MinimumDegreeMatch = 100,
                QueryId = queryId,
                IncludeHistory = false,
                IncludeContained = false,
                ExactTotal = fhirQuery["_total"] == "estimate"
            };

            var hdsiInternal = hdsiQuery = new NameValueCollection();

            var resourceType = fhirType.GetResourceType();
            var map = s_map.Map.FirstOrDefault(o => resourceType.HasValue ? resourceType.Value == o.Resource : !o.ResourceSpecified);

            // Is there a query restriction on this parameter type?
            if(map?.QueryRestriction?.Validate(fhirQuery) == false)
            {
                throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Security, FhirErrorMessages.QueryDoesNotMeetRequirements);
            } 
            foreach (var kv in fhirQuery.AllKeys)
            {

                List<String> value = new List<string>(fhirQuery.GetValues(kv).Length);

                var parmComponents = kv.Split(':');

                // Is the name extension?
                var parmMap = map?.Map.FirstOrDefault(o => o.FhirQuery == parmComponents[0]);
                if (parmMap == null)
                {
                    parmMap = s_default.Map.FirstOrDefault(o => o.FhirQuery == parmComponents[0]);
                }

                if (parmMap == null && kv == "extension")
                {
                    parmMap = new QueryParameterMapProperty()
                    {
                        FhirQuery = "extension",
                        ModelQuery = "extension",
                        FhirType = QueryParameterRewriteType.Tag
                    };
                }
                else if (parmMap == null && kv == "id")
                {
                    parmMap = new QueryParameterMapProperty()
                    {
                        FhirQuery = "id",
                        ModelQuery = "id",
                        FhirType = QueryParameterRewriteType.String
                    };
                }
                else if (parmMap == null)
                {
                    if (s_configuration?.StrictProcessing == true && !s_defaultParameters.Any(r => r.Name == kv))
                    {
                        throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.NotSupported, String.Format(FhirErrorMessages.QueryParameterNotFound, kv));
                    }
                    continue;
                }

                // Valuse
                foreach (var v in fhirQuery.GetValues(kv).SelectMany(v => v.Split(',')))
                {
                    if (String.IsNullOrEmpty(v))
                    {
                        continue;
                    }

                    // Operands
                    bool chop = false;
                    string opValue = String.Empty;
                    string filterValue = v;
                    switch (parmMap.FhirType)
                    {
                        case QueryParameterRewriteType.Int:
                        case QueryParameterRewriteType.Quantity:
                        case QueryParameterRewriteType.Date:
                            if (v.Length > 2)
                            {
                                switch (v.Substring(0, 2))
                                {
                                    case "ap":
                                        chop = true;
                                        opValue = "~";
                                        break;
                                    case "gt":
                                        chop = true;
                                        opValue = ">";
                                        break;
                                    case "ge":
                                        chop = true;
                                        opValue = ">=";
                                        break;
                                    case "lt":
                                        chop = true;
                                        opValue = "<";
                                        break;
                                    case "le":
                                        chop = true;
                                        opValue = "<=";
                                        break;
                                    case "ne":
                                        chop = true;
                                        opValue = "!";
                                        break;
                                    case "eq":
                                        chop = true;
                                        break;
                                    default:
                                        break;
                                }
                            }
                            break;

                    }

                    if (parmComponents.Length > 1)
                    {
                        switch (parmComponents[1])
                        {
                            case "fuzzy":
                            case "approx":
                                opValue = "";
                                filterValue = $":(approx|'{filterValue}')";
                                break;
                            case "contains":
                                opValue = "~";
                                filterValue = $"%{filterValue}%";
                                break;
                            case "exact":
                                opValue = "";
                                break;
                            case "missing":
                                filterValue = "null";
                                chop = false;
                                break;
                            default:
                                throw new FhirException(System.Net.HttpStatusCode.NotImplemented, OperationOutcome.IssueType.Processing, $"Don't understand modifier {parmComponents[1]}");
                        }
                    }
                    else if (parmMap.FhirType == QueryParameterRewriteType.String) // Default string matching is wonky in FHIR but meh we can mimic it at least
                    {
                        opValue = "~";
                        filterValue = $"%{filterValue.Replace(' ', '?')}%";
                        break;
                    }

                    // Validate

                    retVal.ActualParameters.Add(kv, filterValue);
                    value.Add(opValue + filterValue.Substring(chop ? 2 : 0));
                }

                if (value.Count(o => !String.IsNullOrEmpty(o)) == 0)
                {
                    continue;
                }

                // Apply a function
                if (!String.IsNullOrEmpty(parmMap.Function))
                {
                    value = value.Select(o => parmMap.Function.Replace("$1", o)).ToList();
                }

                // Validate?
                if (s_paramValidators.TryGetValue(parmMap.FhirType, out var val))
                {
                    var invalidValue = value.Select(o => !s_parmExtract.IsMatch(o) ? o : s_parmExtract.Match(o).Groups[1].Value).Where(o => !val(o)).FirstOrDefault();
                    if (!String.IsNullOrEmpty(invalidValue))
                    {
                        throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.Value, String.Format(FhirErrorMessages.InvalidQueryParameterFormat, kv, invalidValue));
                    }
                }

                // Query 
                switch (parmMap.FhirType)
                {
                    case QueryParameterRewriteType.Identifier:
                        foreach (var itm in value)
                        {
                            if (itm.Contains("|"))
                            {
                                var segs = itm.Split('|');
                                // Might be a URL
                                if (Uri.TryCreate(segs[0], UriKind.Absolute, out Uri data))
                                {
                                    var aa = ApplicationServiceContext.Current.GetService<IIdentityDomainRepositoryService>().Get(data);
                                    if (aa == null)
                                    {
                                        throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.NotFound, $"No authority for {data} found");
                                    }

                                    // Has an identifier
                                    if (!String.IsNullOrEmpty(segs[1]))
                                    {
                                        hdsiQuery.Add(String.Format("{0}[{1}].value", parmMap.ModelQuery, aa.DomainName), segs[1]);
                                    }
                                    else
                                    {
                                        hdsiQuery.Add(String.Format("{0}.domain", parmMap.ModelQuery), aa.Key.ToString());
                                    }
                                }
                                else
                                {
                                    hdsiQuery.Add(String.Format("{0}[{1}].value", parmMap.ModelQuery, segs[0]), segs[1]);
                                }
                            }
                            else
                            {
                                hdsiQuery.Add(parmMap.ModelQuery + ".value", itm);
                            }
                        }
                        break;
                    case QueryParameterRewriteType.Quantity:
                        foreach (var itm in value)
                        {
                            var queryPath = parmMap.ModelQuery;
                            if (queryPath.Equals("value"))
                            {
                                queryPath = String.Empty;
                            }
                            else
                            {
                                queryPath += ".";
                            }

                            if (itm.Contains("|"))
                            {
                                var segs = itm.Split('|');
                                // Might be a URL
                                if (segs.Length == 3)
                                {
                                    var uom = ApplicationServiceContext.Current.GetService<IConceptRepositoryService>().GetConceptByReferenceTerm(segs[2], segs[1]);
                                    if (uom == null)
                                    {
                                        throw new FhirException(System.Net.HttpStatusCode.BadRequest, OperationOutcome.IssueType.NotFound, $"No concept for {itm} found");
                                    }

                                    hdsiQuery.Add(String.Format("{0}unitOfMeasure", queryPath), uom.Key.ToString());
                                }
                                else
                                {
                                    throw new ArgumentOutOfRangeException(String.Format(ErrorMessages.INVALID_FORMAT, itm, "val|system|code"));
                                }
                            }
                            hdsiQuery.Add(queryPath + "value", itm);
                        }
                        break;
                    case QueryParameterRewriteType.Indicator:
                        var mq = parmMap.ModelQuery.ParseQueryString();
                        foreach (var itm in mq.AllKeys)
                        {
                            Array.ForEach(mq.GetValues(itm), v => hdsiInternal.Add(itm, v));
                        }
                        break;
                    case QueryParameterRewriteType.Concept:
                        foreach (var itm in value)
                        {
                            if (itm.Contains("|"))
                            {
                                var segs = itm.Split('|');

                                string codeSystemUri = segs[0];
                                Core.Model.DataTypes.CodeSystem codeSystem = null;

                                if (codeSystemUri.StartsWith("urn:oid:"))
                                {
                                    codeSystemUri = codeSystemUri.Substring(8);
                                    codeSystem = ApplicationServiceContext.Current.GetService<IRepositoryService<Core.Model.DataTypes.CodeSystem>>().Find(o => o.Oid == codeSystemUri).FirstOrDefault();
                                }
                                else if (codeSystemUri.StartsWith("urn:") || codeSystemUri.StartsWith("http:"))
                                {
                                    codeSystem = ApplicationServiceContext.Current.GetService<IRepositoryService<Core.Model.DataTypes.CodeSystem>>().Find(o => o.Url == codeSystemUri).FirstOrDefault();
                                }
                                else
                                {
                                    codeSystem = ApplicationServiceContext.Current.GetService<IRepositoryService<Core.Model.DataTypes.CodeSystem>>().Find(o => o.Name == codeSystemUri).FirstOrDefault();
                                }

                                s_tracer.TraceInfo("Have translated FHIR domain {0} to {1}", codeSystemUri, codeSystem?.Name);

                                if (codeSystem != null)
                                {
                                    hdsiQuery.Add(String.Format("{0}.referenceTerm[{1}].term.mnemonic", parmMap.ModelQuery, codeSystem.Name), segs[1]);
                                }
                                else
                                {
                                    hdsiQuery.Add(String.Format("{0}.mnemonic", parmMap.ModelQuery), segs[1]);
                                }
                            }
                            else
                            {
                                hdsiQuery.Add(parmMap.ModelQuery + ".referenceTerm.term.mnemonic", itm);
                            }
                        }
                        break;
                    case QueryParameterRewriteType.Reference:
                        foreach (var itm in value)
                        {
                            if (itm.Contains("/"))
                            {
                                var segs = itm.Split('/');
                                hdsiQuery.Add(parmMap.ModelQuery, segs[1]);
                            }
                            else
                            {
                                hdsiQuery.Add(parmMap.ModelQuery, itm);
                            }
                        }
                        break;
                    case QueryParameterRewriteType.Tag:
                        foreach (var itm in value)
                        {
                            if (itm.Contains("|"))
                            {
                                var segs = itm.Split('|');
                                hdsiQuery.Add(String.Format("{0}[{1}].value", parmMap.ModelQuery, segs[0]), segs[1]);
                            }
                            else
                            {
                                hdsiQuery.Add(parmMap.ModelQuery, itm);
                            }
                        }
                        break;

                    default:
                        value.ForEach(o => hdsiInternal.Add(parmMap.ModelQuery, o));
                        break;
                }
            }

            return retVal;
        }
    }
}
