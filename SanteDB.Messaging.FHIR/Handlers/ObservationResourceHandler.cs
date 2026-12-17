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
using DocumentFormat.OpenXml.Packaging;
using Hl7.Fhir.Model;
using Hl7.Fhir.Specification.Snapshot;
using SanteDB.Core.Diagnostics;
using SanteDB.Core.Model.Acts;
using SanteDB.Core.Model.Constants;
using SanteDB.Core.Model.DataTypes;
using SanteDB.Core.Model.Entities;
using SanteDB.Core.Model.Query;
using SanteDB.Core.Model.Roles;
using SanteDB.Core.Security.Services;
using SanteDB.Core.Services;
using SanteDB.Messaging.FHIR.Util;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using static Hl7.Fhir.Model.CapabilityStatement;
using NameValueCollection = System.Collections.Specialized.NameValueCollection;
using Observation = Hl7.Fhir.Model.Observation;
using Patient = Hl7.Fhir.Model.Patient;

namespace SanteDB.Messaging.FHIR.Handlers
{
    /// <summary>
    /// Observation handler
    /// </summary>
    public class ObservationResourceHandler : RepositoryResourceHandlerBase<Observation, Core.Model.Acts.Observation>
    {
        private readonly Tracer m_tracer = Tracer.GetTracer(typeof(ObservationResourceHandler));

        readonly List<Guid> m_AllergyTypes;
        readonly List<Guid> m_ListTypes;

        readonly IRepositoryService<Act> m_ActRepository;
        readonly IRepositoryService<ActRelationship> m_ActRelationshipRepository;
        private readonly IConceptRepositoryService m_conceptRepository;
        const string UUID_PREFIX = "urn:uuid:";

        /// <summary>
        /// Create new resource handler
        /// </summary>
        public ObservationResourceHandler(
            IRepositoryService<Core.Model.Acts.Observation> repository,
            ILocalizationService localizationService,
            IConceptRepositoryService conceptRepository,
            IRepositoryService<Act> actRepository,
            IRepositoryService<ActRelationship> actRelationshipRepository,
            IPolicyEnforcementService pepService)
            : base(repository, localizationService, pepService)
        {
            m_AllergyTypes = conceptRepository.Find(o => o.ConceptSets.Any(cs => cs.Mnemonic == "AllergyIntoleranceCode")).Select(o => o.Key.Value).ToList();
            m_ActRepository = actRepository;
            m_ActRelationshipRepository = actRelationshipRepository;
            this.m_conceptRepository = conceptRepository;
        }

        /// <inheritdoc />
        public override bool CanMapObject(object instance) => instance is Observation ||
            (
                instance is Core.Model.Acts.Observation obs &&
                null != obs.TypeConceptKey &&
                (!m_AllergyTypes.Contains(obs.TypeConceptKey.Value) || obs.TypeConceptKey == ObservationTypeKeys.Condition)
            );


        /// <summary>
        /// Get interactions
        /// </summary>
        protected override IEnumerable<ResourceInteractionComponent> GetInteractions()
        {
            return new[]
            {
                TypeRestfulInteraction.HistoryInstance,
                TypeRestfulInteraction.Read,
                TypeRestfulInteraction.SearchType,
                TypeRestfulInteraction.Vread,
                TypeRestfulInteraction.Delete,
                TypeRestfulInteraction.Create,
                TypeRestfulInteraction.Update
            }.Select(o => new ResourceInteractionComponent
            { Code = o });
        }

        /// <summary>
        /// Get reverse includes
        /// </summary>
        protected override IEnumerable<Resource> GetReverseIncludes(Core.Model.Acts.Observation resource, IEnumerable<IncludeInstruction> reverseIncludePaths)
        {
            throw new NotImplementedException(this.m_localizationService.GetString("error.type.NotImplementedException"));
        }

        /// <summary>
        /// Map to FHIR
        /// </summary>
        protected override Observation MapToFhir(Core.Model.Acts.Observation model)
        {
            var retVal = DataTypeConverter.CreateResource<Observation>(model);
            retVal.Identifier = model.LoadProperty(o => o.Identifiers).Select(o => DataTypeConverter.ToFhirIdentifier(o)).ToList();


            switch (model.StatusConceptKey.ToString().ToUpper())
            {
                case StatusKeyStrings.New:
                case StatusKeyStrings.Active:
                    retVal.Status = ObservationStatus.Preliminary;
                    break;

                case StatusKeyStrings.Cancelled:
                    retVal.Status = ObservationStatus.Cancelled;
                    break;

                case StatusKeyStrings.Nullified:
                    retVal.Status = ObservationStatus.EnteredInError;
                    break;

                case StatusKeyStrings.Completed:
                    if (model.LoadProperty(o => o.Relationships).Any(o => o.RelationshipTypeKey == ActRelationshipTypeKeys.Replaces)) // was amended
                    {
                        retVal.Status = ObservationStatus.Amended;
                    }
                    else
                    {
                        retVal.Status = ObservationStatus.Final;
                    }

                    break;

                case StatusKeyStrings.Obsolete:
                    retVal.Status = ObservationStatus.Unknown;
                    break;
            }

            var components = new Queue<Core.Model.Acts.Observation>(this.LoadComponents(model));
            while (!components.IsNullOrEmpty())
            {
                var component = components.Dequeue();
                var fhirComponent = new Observation.ComponentComponent();
                fhirComponent.Code = DataTypeConverter.ToFhirCodeableConcept(component.TypeConceptKey);
                switch (component)
                {
                    case DateObservation dt:
                        fhirComponent.Value = DataTypeConverter.ToFhirDate(dt.Value);
                        break;
                    case CodedObservation cd:
                        fhirComponent.Value = DataTypeConverter.ToFhirCodeableConcept(cd.ValueKey);
                        break;

                    case QuantityObservation qty:
                        if (!qty.UnitOfMeasureKey.HasValue || qty.UnitOfMeasureKey == NullReasonKeys.NotApplicable) // Just a simple observation
                        {
                            fhirComponent.Value = new FhirDecimal(qty.Value);
                        }
                        else
                        {
                            fhirComponent.Value = DataTypeConverter.ToQuantity(qty.Value, qty.UnitOfMeasureKey, qty.LoadProperty(o => o.UnitOfMeasure));
                        }
                        break;

                    case TextObservation txt:
                        fhirComponent.Value = new FhirString(txt.Value);
                        break;
                    case NumericObservation nm:
                        fhirComponent.Value = new FhirDecimal(nm.Value);
                        break;
                    case UriObservation uri:
                        fhirComponent.Value = new FhirUri(uri.Value);
                        break;
                    case BooleanObservation bl:
                        fhirComponent.Value = new FhirBoolean(bl.Value);
                        break;
                }
                if (fhirComponent.Value == null)
                {
                    foreach (var itm in this.LoadComponents(component))
                    {
                        components.Enqueue(itm);
                    }
                    continue;
                }

                if (component.IsNegated)
                {
                    fhirComponent.DataAbsentReason = DataTypeConverter.ToFhirCodeableConcept(component.ReasonConceptKey);
                    if (fhirComponent.DataAbsentReason == null)
                    {
                        continue;
                    }
                }

                var extensions = ExtensionUtil.CreateExtensions(component, ResourceType.Observation, out var appliedExtensions).ToList();
                fhirComponent.Extension = extensions.Where(e => !e.IsModifierExtension()).ToList();
                fhirComponent.ModifierExtension = extensions.Where(e => e.IsModifierExtension()).ToList();
                retVal.Component.Add(fhirComponent);
            }

            if (model.IsNegated)
            {
                retVal.DataAbsentReason = DataTypeConverter.ToFhirCodeableConcept(model.ReasonConceptKey);
            }
            if (model.StartTime.HasValue || model.StopTime.HasValue)
            {
                retVal.Effective = DataTypeConverter.ToPeriod(model.StartTime, model.StopTime);
            }
            else
            {
                retVal.Effective = DataTypeConverter.ToFhirDateTime(model.ActTime);
            }

            retVal.Code = DataTypeConverter.ToFhirCodeableConcept(model.TypeConceptKey);

            // RCT
            var rct = model.LoadProperty(o => o.Participations).FirstOrDefault(o => o.ParticipationRoleKey == ActParticipationKeys.RecordTarget);

            if (rct != null)
            {
                retVal.Subject = DataTypeConverter.CreateNonVersionedReference<Patient>(rct.LoadProperty<Entity>(nameof(ActParticipation.PlayerEntity)));
            }

            // Performer
            retVal.Performer = model.LoadProperty(o => o.Participations).Where(o => o.ParticipationRoleKey == ActParticipationKeys.Performer)
                .Select(o => DataTypeConverter.CreateNonVersionedReference<Practitioner>(o.LoadProperty<Entity>(nameof(ActParticipation.PlayerEntity))))
                .ToList();

            retVal.Issued = model.CreationTime;

            var category = this.m_conceptRepository.GetRelatedConcepts(model.TypeConceptKey.GetValueOrDefault(), ConceptRelationshipTypeKeys.MemberOf).Where(o => this.m_conceptRepository.IsMember(FhirConstants.ObservationCategoryConceptSetKey, o.Key.Value));

            if (category.Any())
            {
                retVal.Category.AddRange(category.Select(c => DataTypeConverter.ToFhirCodeableConcept(c.Key, FhirConstants.DefaultObservationCategorySystem)));
            }
            else
            {
                var categoryrelationships = m_ActRelationshipRepository.Find(o => o.TargetActKey == model.Key && o.RelationshipTypeKey == ActRelationshipTypeKeys.HasComponent && o.SourceEntity.ClassConceptKey == ActClassKeys.List).ToList();
                categoryrelationships.ForEach(r => r.LoadProperty(selector => selector.SourceEntity));
                retVal.Category = categoryrelationships
                        ?.Select(ar => ar.SourceEntity.TypeConceptKey)
                        ?.Select(t => DataTypeConverter.ToFhirCodeableConcept(t, FhirConstants.DefaultObservationCategorySystem))?.ToList();
            }

            // Value
            switch (model)
                {
                    case DateObservation dt:
                        retVal.Value = DataTypeConverter.ToFhirDate(dt.Value);
                        break;
                    case CodedObservation cd:
                        retVal.Value = DataTypeConverter.ToFhirCodeableConcept(cd.ValueKey);
                        break;

                    case QuantityObservation qty:
                        if (!qty.UnitOfMeasureKey.HasValue || qty.UnitOfMeasureKey == NullReasonKeys.NotApplicable) // Just a simple observation
                        {
                            retVal.Value = new FhirDecimal(qty.Value);
                        }
                        else
                        {
                            retVal.Value = DataTypeConverter.ToQuantity(qty.Value, qty.UnitOfMeasureKey, qty.LoadProperty(o => o.UnitOfMeasure));
                        }
                        break;

                    case TextObservation txt:
                        retVal.Value = new FhirString(txt.Value);
                        break;
                    case NumericObservation nm:
                        retVal.Value = new FhirDecimal(nm.Value);
                        break;
                    case UriObservation uri:
                        retVal.Value = new FhirUri(uri.Value);
                        break;
                    case BooleanObservation bl:
                        retVal.Value = new FhirBoolean(bl.Value);
                        break;
                }

            if (model.InterpretationConceptKey.HasValue)
            {
                retVal.Interpretation = new List<CodeableConcept>
                {
                    DataTypeConverter.ToFhirCodeableConcept(model.InterpretationConceptKey)
                };
            }

            return retVal;
        }

        private IEnumerable<Core.Model.Acts.Observation> LoadComponents(Core.Model.Acts.Observation obj) => obj.LoadProperty(o => o.Relationships).Where(obs => obs.RelationshipTypeKey == ActRelationshipTypeKeys.HasComponent && obs.ClassificationKey == RelationshipClassKeys.ContainedObjectLink)?.Select(o => o.LoadProperty(p => p.TargetAct)).OfType<Core.Model.Acts.Observation>();

        /// <summary>
        /// Map to model
        /// </summary>
        protected override Core.Model.Acts.Observation MapToModel(Observation resource)
        {
            //value type and value
            Core.Model.Acts.Observation retVal;
            switch (resource.Value)
            {
                case FhirDateTime fdt:
                    retVal = new DateObservation
                    {
                        Value = fdt.ToDateTime(),
                        Relationships = new List<ActRelationship>(),
                        Participations = new List<ActParticipation>()
                    };
                    break;

                case CodeableConcept codeableConcept:
                    retVal = new CodedObservation
                    {
                        Value = DataTypeConverter.ToConcept(codeableConcept),
                        Relationships = new List<ActRelationship>(),
                        Participations = new List<ActParticipation>()
                    };
                    break;

                case Quantity quantity:
                    retVal = new QuantityObservation
                    {
                        Value = quantity.Value.Value,
                        UnitOfMeasureKey = DataTypeConverter.ToConcept(quantity.Unit, string.IsNullOrWhiteSpace(quantity.System) ? FhirConstants.DefaultQuantityUnitSystem : quantity.System)?.Key ??
                            NullReasonKeys.NotApplicable,
                        Relationships = new List<ActRelationship>(),
                        Participations = new List<ActParticipation>()
                    };
                    break;

                case FhirString fhirString:
                    retVal = new TextObservation
                    {
                        Value = fhirString.Value,
                        Participations = new List<ActParticipation>()
                    };
                    break;
                case FhirBoolean fhirBool:
                    retVal = new BooleanObservation()
                    {
                        Value = fhirBool.Value,
                        Participations = new List<ActParticipation>()
                    };
                    break;
                case FhirDecimal fhirDecimal:
                    retVal = new NumericObservation()
                    {
                        Value = fhirDecimal.Value,
                        Participations = new List<ActParticipation>()
                    };
                    break;
                case FhirUri fhirUri:
                    retVal = new UriObservation()
                    {
                        Value = fhirUri.Value,
                        Participations = new List<ActParticipation>()
                    };
                    break;
                default:
                    retVal = new Core.Model.Acts.Observation();
                    break;
            }
            retVal.Identifiers = resource.Identifier.Select(DataTypeConverter.ToActIdentifier).ToList();

            // Allow for fetching of existing via ID
            if (!Guid.TryParse(resource.Id, out var key))
            {
                key = Guid.NewGuid();
            }
            else
            {
                foreach (var vid in retVal.Identifiers.Where(i => i.LoadProperty(o => o.IdentityDomain).IsUnique))
                {
                    var existingKey = this.QueryInternal(o => o.Identifiers.Where(i => i.IdentityDomainKey == vid.IdentityDomainKey).Any(i => i.Value == vid.Value)).Select(o => o.Key).FirstOrDefault();
                    if (existingKey.HasValue)
                    {
                        key = existingKey.Value;
                        break;
                    }
                }
            }
            retVal.Key = key;
            DataTypeConverter.SetModelPolicies(retVal, resource.Meta?.Security);

            retVal.Extensions = resource.Extension.Select(o => DataTypeConverter.ToActExtension(o, retVal, false)).Concat(resource.ModifierExtension.Select(o => DataTypeConverter.ToActExtension(o, retVal, true))).OfType<ActExtension>().ToList();
            retVal.Notes = DataTypeConverter.ToNote<ActNote>(resource.Text);

            retVal.MoodConceptKey = MoodConceptKeys.Eventoccurrence;

            retVal.Key = Guid.TryParse(resource.Id, out var id) ? id : Guid.NewGuid();

            // Observation
            var status = resource.Status;

            if (resource.DataAbsentReason != null)
            {
                retVal.IsNegated = true;
                retVal.ReasonConcept = DataTypeConverter.ToConcept(resource.DataAbsentReason);
            }

            //status concept key
            switch (status)
            {
                case ObservationStatus.Preliminary:
                    retVal.StatusConceptKey = StatusKeys.Active;
                    break;
                case ObservationStatus.Cancelled:
                    retVal.StatusConceptKey = StatusKeys.Cancelled;
                    break;
                case ObservationStatus.EnteredInError:
                    retVal.StatusConceptKey = StatusKeys.Nullified;
                    break;
                case ObservationStatus.Final:
                    retVal.StatusConceptKey = StatusKeys.Completed;
                    break;
                case ObservationStatus.Amended:
                case ObservationStatus.Corrected:
                    throw new NotSupportedException(this.m_localizationService.GetString("error.messaging.fhir.observationStatus"));
                case ObservationStatus.Unknown:
                    retVal.StatusConceptKey = StatusKeys.Obsolete;
                    break;

            }

            //Effective 

            switch (resource.Effective)
            {
                case Period period:
                    retVal.StartTime = DataTypeConverter.ToDateTimeOffset(period.Start);
                    retVal.StopTime = DataTypeConverter.ToDateTimeOffset(period.End);
                    break;

                case FhirDateTime fhirDateTime:
                    retVal.ActTime = DataTypeConverter.ToDateTimeOffset(fhirDateTime) ?? DateTimeOffset.MinValue;
                    break;
            }


            retVal.TypeConcept = DataTypeConverter.ToConcept(resource.Code);


            //issued
            if (resource.Issued.HasValue)
            {
                retVal.CreationTime = (DateTimeOffset)resource.Issued;
            }

            //interpretation
            if (resource.Interpretation.Any())
            {
                retVal.InterpretationConcept = resource.Interpretation.Select(DataTypeConverter.ToConcept).Where(c => null != c).FirstOrDefault();
            }


            //subject
            retVal.Participations = new List<ActParticipation>();
            if (resource.Subject != null)
            {


                // if the subject is a UUID then add the record target key
                // otherwise attempt to resolve the reference
                var subject = resource.Subject.Reference.StartsWith(UUID_PREFIX) ?
                    new ActParticipation(ActParticipationKeys.RecordTarget, Guid.Parse(resource.Subject.Reference.Substring(UUID_PREFIX.Length))) :
                    new ActParticipation(ActParticipationKeys.RecordTarget, DataTypeConverter.ResolveEntity<Core.Model.Roles.Patient>(resource.Subject, resource));

                retVal.Participations.Add(subject);
                //else 
                //{
                //    this.m_tracer.TraceError("Only UUID references are supported");
                //    throw new NotSupportedException(this.m_localizationService.FormatString("error.type.NotSupportedException.paramOnlySupported", new 
                //    { 
                //        param = "UUID"
                //    }));
                //}

                var patientkey = subject.PlayerEntityKey.Value;

                // TODO: Re-check this mapping
                if (resource.Category?.Count > 0)
                {
                    var patientlists = m_ActRepository.Find(act => act.ClassConceptKey == ActClassKeys.List
                            && act.Participations.Any(p => p.ParticipationRoleKey == ActParticipationKeys.RecordTarget && p.PlayerEntityKey == patientkey));

                    foreach (var category in resource.Category)
                    {
                        if (null == category)
                        {
                            continue;
                        }

                        var listtypeconcept = DataTypeConverter.ToConcept(category);

                        if (null == listtypeconcept) //List type is unknown.
                        {
                            throw new KeyNotFoundException(m_localizationService.GetString("error.messaging.fhir.observationResource.categoryNotFound", new
                            {
                                code = category.GetCoding()?.Code,
                                system = category.GetCoding()?.System
                            }));
                        }

                        var categorylist = patientlists.Where(l => l.TypeConceptKey == listtypeconcept.Key).FirstOrDefault();

                        if (null == categorylist)
                        {
                            categorylist = new Act
                            {
                                ClassConceptKey = ActClassKeys.List,
                                TypeConceptKey = listtypeconcept.Key,
                                MoodConceptKey = MoodConceptKeys.Eventoccurrence,
                                CreationTime = DateTimeOffset.Now,
                                ActTime = DateTimeOffset.Now
                            };

                            categorylist.Participations = new List<ActParticipation>()
                            {
                                new ActParticipation { ParticipationRoleKey = ActParticipationKeys.RecordTarget, PlayerEntityKey = patientkey }
                            };

                            categorylist = m_ActRepository.Insert(categorylist);
                        }

                        //categorylist.Relationships.Add(new ActRelationship
                        //{
                        //    TargetAct = retVal,
                        //    RelationshipTypeKey = ActRelationshipTypeKeys.HasComponent
                        //});

                        retVal.Relationships.Add(new ActRelationship { SourceEntity = categorylist, TargetAct = retVal, RelationshipTypeKey = ActRelationshipTypeKeys.HasComponent });
                    }
                }
            }



            //performer
            if (resource.Performer.Any())
            {
                foreach (var res in resource.Performer)
                {
                    retVal.Participations.Add(res.Reference.StartsWith(UUID_PREFIX) ?
                        new ActParticipation(ActParticipationKeys.Performer, Guid.Parse(res.Reference.Substring(UUID_PREFIX.Length))) :
                        new ActParticipation(ActParticipationKeys.Performer, DataTypeConverter.ResolveEntity<Provider>(res, resource)));

                    //if (res.Reference.StartsWith("urn:uuid:"))
                    //{
                    //    retVal.Participations.Add(new ActParticipation(ActParticipationKey.Performer, Guid.Parse(res.Reference.Substring(9))));
                    //}
                    //else 
                    //{
                    //    this.m_tracer.TraceError("Only UUID references are supported");
                    //    throw new NotSupportedException(this.m_localizationService.FormatString("error.type.NotSupportedException.paramOnlySupported", new 
                    //    { 
                    //        param = "UUID"
                    //    }));
                    //}
                }
            }
            retVal.LoadProperty(o => o.Relationships);


            if (resource.Component?.Any() == true)
            {
                foreach (var itm in resource.Component)
                {
                    SanteDB.Core.Model.Acts.Observation compObs = null;
                    switch (itm.Value)
                    {
                        case FhirDateTime fdt:
                            compObs = new DateObservation
                            {
                                Value = fdt.ToDateTime(),
                                Relationships = new List<ActRelationship>(),
                                Participations = new List<ActParticipation>()
                            };
                            break;

                        case CodeableConcept codeableConcept:
                            compObs = new CodedObservation
                            {
                                Value = DataTypeConverter.ToConcept(codeableConcept),
                                Relationships = new List<ActRelationship>(),
                                Participations = new List<ActParticipation>()
                            };
                            break;

                        case Quantity quantity:
                            compObs = new QuantityObservation
                            {
                                Value = quantity.Value.Value,
                                UnitOfMeasure = DataTypeConverter.ToConcept(quantity.Unit, string.IsNullOrWhiteSpace(quantity.System) ? FhirConstants.DefaultQuantityUnitSystem : quantity.System),
                                Relationships = new List<ActRelationship>(),
                                Participations = new List<ActParticipation>()
                            };
                            break;

                        case FhirString fhirString:
                            compObs = new TextObservation
                            {
                                Value = fhirString.Value,
                                Participations = new List<ActParticipation>()
                            };
                            break;

                        case FhirBoolean fhirBoolean:
                            compObs = new BooleanObservation()
                            {
                                Value = fhirBoolean.Value,
                                Participations = new List<ActParticipation>()
                            };
                            break;
                        case FhirUri fhirUri:
                            compObs = new UriObservation()
                            {
                                Value = fhirUri.Value,
                                Participations = new List<ActParticipation>()
                            };
                            break;
                        case FhirDecimal fhirDecimal:
                            compObs = new NumericObservation()
                            {
                                Value = fhirDecimal.Value,
                                Participations = new List<ActParticipation>()
                            };
                            break;
                        default:
                            throw new NotSupportedException();
                    }
                    compObs.TypeConcept = DataTypeConverter.ToConcept(itm.Code);
                    compObs.InterpretationConcept = DataTypeConverter.ToConcept(itm.Interpretation.FirstOrDefault());

                    if (itm.DataAbsentReason != null)
                    {
                        compObs.IsNegated = true;
                        compObs.ReasonConcept = DataTypeConverter.ToConcept(itm.DataAbsentReason);
                    }

                    DataTypeConverter.AddExtensions(compObs, itm);
                    compObs.ActTime = compObs.ActTime ?? retVal.ActTime;
                    compObs.StartTime = compObs.StartTime ?? retVal.StartTime;
                    compObs.StopTime = compObs.StopTime ?? retVal.StopTime;
                    retVal.Relationships.Add(new ActRelationship(ActRelationshipTypeKeys.HasComponent, compObs) { ClassificationKey = RelationshipClassKeys.ContainedObjectLink });
                }
            }

            // to bypass constraint at function 'CK_IS_CD_SET_MEM'
            retVal.MoodConceptKey = ActMoodKeys.Eventoccurrence;

            return retVal;
        }

        ///<inheritdoc />
        protected override IQueryResultSet<Core.Model.Acts.Observation> QueryInternal(Expression<Func<Core.Model.Acts.Observation, bool>> query, NameValueCollection fhirParameters = null, NameValueCollection hdsiParameters = null)
        {

            if (hdsiParameters != null)
            {
                hdsiParameters.Add("participation[RecordTarget].player.classConcept", EntityClassKeyStrings.Patient); // Only patient targeted observations
                hdsiParameters.Add("typeConcept", $"!{ObservationTypeKeys.Condition}");
                hdsiParameters.Add("typeConcept", $"!{ObservationTypeKeys.Problem}");
                // Not part of a grouper, observation, or cluster
                hdsiParameters.Add("relationship[relationshipType=78B9540F-438B-4B6F-8D83-AAF4979DBC64&classification=B23A00BB-34B0-4704-AC5B-53330A8852B3&source.classConcept=28d022c6-8a8b-47c4-9e6a-2bc67308739e&source.classConcept=d38091b5-9065-4721-8a1f-bfbb3b4bf447&source.classConcept=6143087c-5fbf-41ba-b25d-8b780900883d]", "null");
            }

            if (fhirParameters != null && fhirParameters["value-concept"] != null)
            {
                var predicate = QueryExpressionParser.BuildLinqExpression<CodedObservation>(hdsiParameters);
                return this.QueryInternalEx<CodedObservation>(predicate, fhirParameters, hdsiParameters).AsResultSet<Core.Model.Acts.Observation>();
            }
            else if (fhirParameters != null && fhirParameters["value-quantity"] != null)
            {
                var predicate = QueryExpressionParser.BuildLinqExpression<QuantityObservation>(hdsiParameters);
                return this.QueryInternalEx<QuantityObservation>(predicate, fhirParameters, hdsiParameters).AsResultSet<Core.Model.Acts.Observation>();
            }
            else
            {
                var predicate = QueryExpressionParser.BuildLinqExpression<Core.Model.Acts.Observation>(hdsiParameters);
                return base.QueryInternal(predicate, fhirParameters, hdsiParameters);
            }
        }

        /// <summary>
        /// Get included resources
        /// </summary>
        protected override IEnumerable<Resource> GetIncludes(Core.Model.Acts.Observation resource, IEnumerable<IncludeInstruction> includePaths)
        {
            throw new NotImplementedException(this.m_localizationService.GetString("error.type.NotImplementedException"));
        }

        /// <inheritdoc/>
        public override StructureDefinition GetStructureDefinition()
        {
            var retVal = base.GetStructureDefinition();

            retVal.ConstrainField("value")
                .WithType(new FHIRAllTypes[]
                {
                    FHIRAllTypes.DateTime,
                    FHIRAllTypes.String,
                    FHIRAllTypes.Boolean,
                    FHIRAllTypes.CodeableConcept,
                    FHIRAllTypes.Quantity,
                    FHIRAllTypes.Url,
                    FHIRAllTypes.Integer
                })
                .WithMinOccurs(1)
                .WithMaxOccurs("1")
                .WithDefinition("The type of value will dictate the type of observation registered in the SanteDB CDR (i.e. QuantityObservation, CodedObservation, TextObservation, DateObservation, UrlObservation, etc.)")
                .Mapping<SanteDB.Core.Model.Acts.Observation>(o => o.ValueType);

            retVal.ConstrainField("basedOn").NotSupported();
            retVal.ConstrainField("partOf").NotSupported();

            retVal.ConstrainField("category")
                .WithDefinition("This value should not be supplied by sender, the iCDR will populate based on the `memberOf` relationship of the observation type")
                .Mapping<Act>(o => o.TypeConcept.Relationships.Where(r => r.RelationshipType.Mnemonic == "MemberOf").FirstOrDefault().TargetConcept);

            retVal.ConstrainField("focus").NotSupported();
            retVal.ConstrainField("bodySite").NotSupported();
            retVal.ConstrainField("method").NotSupported();
            retVal.ConstrainField("specimen").NotSupported();
            retVal.ConstrainField("device").NotSupported();
            retVal.ConstrainField("referenceRange").NotSupported();
            retVal.ConstrainField("hasMember").NotSupported();
            retVal.ConstrainField("derivedFrom").NotSupported();

            retVal.ConstrainField("component")
                .WithDefinition("Will create a HasComponent relationship")
                .Mapping<Act>(o => o.Relationships.Where(r => r.RelationshipType.Mnemonic == "HasComponent").FirstOrDefault().TargetAct);

            retVal.ConstrainField("component.referenceRange").NotSupported();
            retVal.ConstrainField("component.value")
                .WithType(new FHIRAllTypes[]
                {
                    FHIRAllTypes.DateTime,
                    FHIRAllTypes.String,
                    FHIRAllTypes.Boolean,
                    FHIRAllTypes.CodeableConcept,
                    FHIRAllTypes.Quantity,
                    FHIRAllTypes.Url,
                    FHIRAllTypes.Integer
                })
                .WithMinOccurs(1)
                .WithMaxOccurs("1")
                .WithDefinition("The type of value will dictate the type of observation registered in the SanteDB CDR (i.e. QuantityObservation, CodedObservation, TextObservation, DateObservation, UrlObservation, etc.)");

            return retVal;
        }

    }
}