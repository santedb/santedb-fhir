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
using DynamicExpresso;
using Hl7.Fhir.Model;
using Hl7.Fhir.Specification.Snapshot;
using SanteDB.Core;
using SanteDB.Core.Model.Acts;
using SanteDB.Core.Model.Constants;
using SanteDB.Core.Model.DataTypes;
using SanteDB.Core.Model.Entities;
using SanteDB.Core.Model.Query;
using SanteDB.Core.Security;
using SanteDB.Core.Security.Services;
using SanteDB.Core.Services;
using SanteDB.Messaging.FHIR.Util;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Linq.Expressions;
using static Hl7.Fhir.Model.CapabilityStatement;

namespace SanteDB.Messaging.FHIR.Handlers
{
    /// <summary>
    /// Allergy / intolerance resource handler
    /// </summary>
    public class AllergyIntoleranceResourceHandler : RepositoryResourceHandlerBase<AllergyIntolerance, CodedObservation>
    {
        // Applicable type concepts
        private List<Guid> m_typeConcepts;

        /// <summary>
        /// Type concepts
        /// </summary>
        public AllergyIntoleranceResourceHandler(IRepositoryService<CodedObservation> repo, IRepositoryService<Concept> conceptRepo, ILocalizationService localizationService, IPolicyEnforcementService pepService) : base(repo, localizationService, pepService)
        {
            this.m_typeConcepts = conceptRepo.Find(o => o.ConceptSets.Any(cs => cs.Mnemonic == "AllergyIntoleranceCode")).Select(o => o.Key.Value).ToList();
        }

        /// <summary>
        /// Can map this object
        /// </summary>
        /// <param name="instance"></param>
        /// <returns></returns>
        public override bool CanMapObject(object instance) => instance is AllergyIntolerance ||
            instance is CodedObservation cobs && this.m_typeConcepts.Contains(cobs.TypeConceptKey.GetValueOrDefault());

        /// <summary>
        /// Map coded allergy intolerance resource to FHIR
        /// </summary>
		protected override AllergyIntolerance MapToFhir(CodedObservation model)
        {
            using (var datactx = DataPersistenceControlContext.Create(loadMode: LoadMode.FullLoad).WithName("FHIR"))
            {
                var retVal = DataTypeConverter.CreateResource<AllergyIntolerance>(model);

                retVal.Identifier = model.LoadCollection<ActIdentifier>(nameof(model.Identifiers)).Select(DataTypeConverter.ToFhirIdentifier).ToList();


                string status = null;
                if (model.StatusConceptKey == StatusKeys.Active)
                {
                    status = "active";
                }
                else if (model.StatusConceptKey == StatusKeys.Completed)
                {
                    status = "resolved";
                }
                else if (model.StatusConceptKey == StatusKeys.Inactive || model.StatusConceptKey == StatusKeys.Obsolete)
                {
                    status = "inactive";
                }

                if (model.StatusConceptKey == StatusKeys.Nullified)
                {
                    retVal.VerificationStatus = new CodeableConcept("http://hl7.org/fhir/ValueSet/allergyintolerance-verification", "entered-in-error");
                }
                else if (null != status)
                {
                    retVal.ClinicalStatus = new CodeableConcept("http://hl7.org/fhir/ValueSet/allergyintolerance-clinical", status);
                }

                if (model.StartTime.HasValue || model.StopTime.HasValue)
                {
                    retVal.Onset = new Period
                    {
                        StartElement = model.StartTime.HasValue ? DataTypeConverter.ToFhirDateTime(model.StartTime) : null,
                        EndElement = model.StopTime.HasValue ? DataTypeConverter.ToFhirDateTime(model.StopTime) : null
                    };
                }
                else
                {
                    retVal.Onset = DataTypeConverter.ToFhirDateTime(model.ActTime);
                }

                retVal.RecordedDateElement = DataTypeConverter.ToFhirDateTime(model.CreationTime);

                var participations = model.LoadCollection<ActParticipation>(nameof(model.Participations));

                var recordtarget = participations.FirstOrDefault(p => p.ParticipationRoleKey == ActParticipationKeys.RecordTarget);

                if (null != recordtarget)
                {
                    retVal.Patient = DataTypeConverter.CreateNonVersionedReference<Patient>(recordtarget.LoadProperty<Entity>(nameof(recordtarget.PlayerEntity)));
                }

                var asserter = participations.FirstOrDefault(p => p.ParticipationRoleKey == ActParticipationKeys.Authororiginator);

                if (null != asserter)
                {
                    retVal.Asserter = DataTypeConverter.CreateNonVersionedReference<Practitioner>(asserter.LoadProperty<Entity>(nameof(asserter.PlayerEntity)));
                }

                if (model.TypeConceptKey == IntoleranceObservationTypeKeys.OtherIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Intolerance;
                    retVal.CategoryElement.Clear();
                }
                else if (model.TypeConceptKey == IntoleranceObservationTypeKeys.DrugIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Allergy;
                    retVal.Category = new AllergyIntolerance.AllergyIntoleranceCategory?[] { AllergyIntolerance.AllergyIntoleranceCategory.Medication };
                }
                else if (model.TypeConceptKey == IntoleranceObservationTypeKeys.DrugNonAllergyIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Intolerance;
                    retVal.Category = new AllergyIntolerance.AllergyIntoleranceCategory?[] { AllergyIntolerance.AllergyIntoleranceCategory.Medication };
                }
                else if (model.TypeConceptKey == IntoleranceObservationTypeKeys.FoodIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Allergy;
                    retVal.Category = new AllergyIntolerance.AllergyIntoleranceCategory?[] { AllergyIntolerance.AllergyIntoleranceCategory.Food };
                }
                else if (model.TypeConceptKey == IntoleranceObservationTypeKeys.FoodNonAllergyIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Intolerance;
                    retVal.Category = new AllergyIntolerance.AllergyIntoleranceCategory?[] { AllergyIntolerance.AllergyIntoleranceCategory.Food };
                }
                else if (model.TypeConceptKey == IntoleranceObservationTypeKeys.EnvironmentalIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Allergy;
                    retVal.Category = new AllergyIntolerance.AllergyIntoleranceCategory?[] { AllergyIntolerance.AllergyIntoleranceCategory.Environment };
                }
                else if (model.TypeConceptKey == IntoleranceObservationTypeKeys.EnvironmentalNonAllergyIntolerance)
                {
                    retVal.Type = AllergyIntolerance.AllergyIntoleranceType.Intolerance;
                    retVal.Category = new AllergyIntolerance.AllergyIntoleranceCategory?[] { AllergyIntolerance.AllergyIntoleranceCategory.Environment };
                }
                else
                {
                    //TODO: Throw exception here, cannot translate.
                }

                var author = model.LoadProperty(o => o.Participations).FirstOrDefault(p => p.ParticipationRoleKey == ActParticipationKeys.Authororiginator);
                if (author != null) {
                    retVal.Recorder = DataTypeConverter.CreateNonVersionedReference<Practitioner>(author.PlayerEntityKey);
                }

                var actrelationshipservice = ApplicationServiceContext.Current.GetService<IDataPersistenceService<ActRelationship>>();


                var encounter = actrelationshipservice.Query(o => o.TargetActKey == model.Key && o.RelationshipTypeKey == ActRelationshipTypeKeys.HasComponent && o.SourceEntity.ClassConceptKey == ActClassKeys.Encounter, AuthenticationContext.SystemPrincipal).Select(o => o.SourceEntityKey).FirstOrDefault();
                if(encounter.HasValue)
                {
                    retVal.Encounter = DataTypeConverter.CreateNonVersionedReference<Encounter>(encounter);
                }

                var criticality = actrelationshipservice.Query(actr => actr.SourceEntityKey == model.Key && actr.RelationshipTypeKey == ActRelationshipTypeKeys.HasComponent && actr.TargetAct.TypeConceptKey == ObservationTypeKeys.Severity, AuthenticationContext.Current.Principal)?.FirstOrDefault();

                if (null == criticality)
                {
                    var contextAct = actrelationshipservice.Query(o => o.TargetActKey == model.Key, AuthenticationContext.Current.Principal).FirstOrDefault();

                    if (contextAct != null)
                    {
                        criticality = actrelationshipservice.Query(o => o.SourceEntityKey == contextAct.SourceEntityKey && o.RelationshipTypeKey == ActRelationshipTypeKeys.HasComponent && o.TargetAct.TypeConceptKey == ObservationTypeKeys.Severity, AuthenticationContext.Current.Principal)?.FirstOrDefault();
                    }
                }

                if (null != criticality)
                {
                    retVal.Criticality = DataTypeConverter.ToFhirEnumeration<AllergyIntolerance.AllergyIntoleranceCriticality>((criticality.TargetAct as CodedObservation).ValueKey, "http://hl7.org/fhir/ValueSet/allergy-intolerance-criticality");
                }

                var manifestations = (actrelationshipservice, model).GetRelatedActs<CodedObservation>(ActRelationshipTypeKeys.HasManifestation, ObservationTypeKeys.Symptom);

                foreach (var manifestation in manifestations)
                {
                    var reaction = new AllergyIntolerance.ReactionComponent();

                    reaction.OnsetElement = DataTypeConverter.ToFhirDateTime(manifestation.ActTime);
                    reaction.Manifestation.Add(DataTypeConverter.ToFhirCodeableConcept(manifestation.ValueKey));

                    var severity = (actrelationshipservice, manifestation).GetFirstOrDefaultRelatedAct<CodedObservation>(ActRelationshipTypeKeys.HasComponent, ObservationTypeKeys.Severity);
                    if (null != severity)
                    {
                        reaction.SeverityElement = DataTypeConverter.ToFhirCode<AllergyIntolerance.AllergyIntoleranceSeverity>(severity?.ValueKey);
                    }

                    retVal.Reaction.Add(reaction);
                }

                retVal.Code = DataTypeConverter.ToFhirCodeableConcept(model.ValueKey);

                retVal.Note = model.LoadProperty(o => o.Notes).Select(o => DataTypeConverter.ToAnnotation(o)).ToList();

                return retVal;
            }
        }

        /// <summary>
        /// Map allergy intolerance from FHIR to a coded observation
        /// </summary>
		protected override CodedObservation MapToModel(AllergyIntolerance resource)
        {
            var retVal = new CodedObservation
            {
                Relationships = new List<ActRelationship>(),
                Participations = new List<ActParticipation>(),
                Identifiers = resource.Identifier.Select(DataTypeConverter.ToActIdentifier).ToList(),
                MoodConceptKey = MoodConceptKeys.Eventoccurrence,
                Notes = DataTypeConverter.ToNote<ActNote>(resource.Text)
            };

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
                    if(existingKey.HasValue)
                    {
                        key = existingKey.Value;
                        break;
                    }
                }
            }
            retVal.Key = key;
            DataTypeConverter.SetModelPolicies(retVal, resource.Meta?.Security);


            switch (resource.ClinicalStatus.TypeName)
            {
                case "active":
                    retVal.StatusConceptKey = StatusKeys.Active;
                    break;
                case "resolved":
                    retVal.StatusConceptKey = StatusKeys.Completed;
                    break;
                case "inactive":
                    retVal.StatusConceptKey = StatusKeys.Inactive;
                    break;
            }

            if (resource.VerificationStatus?.TypeName == "entered-in-error")
            {
                retVal.StatusConceptKey = StatusKeys.Nullified;
            }

            if (resource.Onset is Period onset)
            {
                retVal.StartTime = DataTypeConverter.ToDateTimeOffset(onset.StartElement);
                retVal.StopTime = DataTypeConverter.ToDateTimeOffset(onset.EndElement);
            }
            else if (resource.Onset is FhirDateTime acttime)
            {
                retVal.ActTime = DataTypeConverter.ToDateTimeOffset(acttime);
            }

            if (null != resource.Patient)
            {
                retVal.Participations.Add(resource.Patient.Reference.StartsWith("urn:uuid:") ?
                    new ActParticipation(ActParticipationKeys.RecordTarget, Guid.Parse(resource.Patient.Reference.Substring(9))) :
                    new ActParticipation(ActParticipationKeys.RecordTarget, DataTypeConverter.ResolveEntity<Core.Model.Roles.Patient>(resource.Patient, resource))
                    );
            }

            if (null != resource.Asserter)
            {
                retVal.Participations.Add(resource.Asserter.Reference.StartsWith("urn:uuid:") ?
                    new ActParticipation(ActParticipationKeys.Authororiginator, Guid.Parse(resource.Asserter.Reference.Substring(9))) :
                    new ActParticipation(ActParticipationKeys.Authororiginator, DataTypeConverter.ResolveEntity<Core.Model.Roles.Provider>(resource.Asserter, resource))
                    );
            }
            else if (null != resource.Recorder)
            {
                retVal.Participations.Add(resource.Asserter.Reference.StartsWith("urn:uuid:") ?
                    new ActParticipation(ActParticipationKeys.Authororiginator, Guid.Parse(resource.Recorder.Reference.Substring(9))) :
                    new ActParticipation(ActParticipationKeys.Authororiginator, DataTypeConverter.ResolveEntity<Core.Model.Roles.Provider>(resource.Recorder, resource))
                    );
            }

            if (null != resource.RecordedDateElement)
            {
                retVal.CreationTime = DataTypeConverter.ToDateTimeOffset(resource.RecordedDateElement).GetValueOrDefault();
            }

            //HACK: Need to rewrite this logic to be extensible.

            bool isintolerance = resource.Type == AllergyIntolerance.AllergyIntoleranceType.Intolerance;

            switch (resource.Category.Where(c => null != c).FirstOrDefault())
            {
                case AllergyIntolerance.AllergyIntoleranceCategory.Biologic:
                    retVal.TypeConceptKey = isintolerance ? IntoleranceObservationTypeKeys.OtherIntolerance : (Guid?)null;
                    break;
                case AllergyIntolerance.AllergyIntoleranceCategory.Medication:
                    retVal.TypeConceptKey = isintolerance ? IntoleranceObservationTypeKeys.DrugNonAllergyIntolerance : IntoleranceObservationTypeKeys.DrugIntolerance;
                    break;
                case AllergyIntolerance.AllergyIntoleranceCategory.Food:
                    retVal.TypeConceptKey = isintolerance ? IntoleranceObservationTypeKeys.FoodNonAllergyIntolerance : IntoleranceObservationTypeKeys.FoodIntolerance;
                    break;
                case AllergyIntolerance.AllergyIntoleranceCategory.Environment:
                    retVal.TypeConceptKey = isintolerance ? IntoleranceObservationTypeKeys.EnvironmentalNonAllergyIntolerance : IntoleranceObservationTypeKeys.EnvironmentalIntolerance;
                    break;
                default:
                    break;
            }

            if (resource.Criticality != null)
            {
                var criticalityTarget = new CodedObservation
                {
                    Value = DataTypeConverter.ToConcept(resource.CriticalityElement.ObjectValue.ToString(), "http://hl7.org/fhir/ValueSet/allergy-intolerance-criticality"),
                    TypeConceptKey = ObservationTypeKeys.Severity,
                    MoodConceptKey = MoodConceptKeys.Eventoccurrence,
                    ActTime = retVal.ActTime,
                    StartTime = retVal.StartTime,
                    StopTime = retVal.StopTime
                };
                retVal.Relationships.Add(new ActRelationship(ActRelationshipTypeKeys.HasComponent, criticalityTarget));
            }

            if (null != resource.Encounter)
            {
                retVal.Relationships.Add(new ActRelationship()
                {
                    SourceEntityKey = DataTypeConverter.ToActIdentifier(resource.Encounter.Identifier)?.SourceEntityKey,
                    RelationshipTypeKey = ActRelationshipTypeKeys.HasComponent
                });
            }

            if (resource.Reaction?.Any() == true)
            {
                foreach (var reaction in resource.Reaction)
                {
                    if (reaction.Manifestation?.Any() == true)
                    {
                        foreach (var manifestation in reaction.Manifestation)
                        {
                            var reactionTarget = new CodedObservation
                            {
                                MoodConceptKey = MoodConceptKeys.Eventoccurrence,
                                TypeConceptKey = ObservationTypeKeys.Symptom,
                                ActTime = Convert.ToDateTime(reaction.OnsetElement),
                                Relationships = new List<ActRelationship>()
                            };
                            reactionTarget.Value = DataTypeConverter.ToConcept(manifestation);

                            if (null != reaction.Substance)
                            {
                                //TODO: how to map a substance to an administration here?
                            }

                            if (null != reaction.Severity)
                            {
                                var severity = new CodedObservation
                                {
                                    MoodConceptKey = MoodConceptKeys.Eventoccurrence,
                                    TypeConceptKey = ObservationTypeKeys.Severity
                                };

                                severity.Value = DataTypeConverter.ToConcept(reaction.SeverityElement?.ObjectValue?.ToString(), "http://hl7.org/fhir/ValueSet/reaction-event-severity");

                                reactionTarget.Relationships.Add(new ActRelationship(ActRelationshipTypeKeys.HasComponent, severity));
                            }

                            retVal.Relationships.Add(new ActRelationship(ActRelationshipTypeKeys.HasManifestation, reactionTarget));
                        }

                    }



                }
            }

            retVal.Value = DataTypeConverter.ToConcept(resource.Code);

            return retVal;
        }

        /// <summary>
        /// Query which filters only allergies and intolerances
        /// </summary>
        protected override IQueryResultSet<CodedObservation> QueryInternal(Expression<Func<CodedObservation, bool>> query, NameValueCollection fhirParameters = null, NameValueCollection hdsiParameters = null)
        {
            var anyRef = base.CreateConceptSetFilter(ConceptSetKeys.AllergyIntoleranceTypes, query.Parameters[0]);
            query = System.Linq.Expressions.Expression.Lambda<Func<CodedObservation, bool>>(System.Linq.Expressions.Expression.AndAlso(query.Body, anyRef), query.Parameters);
            return base.QueryInternal(query, fhirParameters, hdsiParameters);
        }


        /// <summary>
        /// Get interactions
        /// </summary>
        protected override IEnumerable<ResourceInteractionComponent> GetInteractions()
        {
            return new TypeRestfulInteraction[]
            {
                TypeRestfulInteraction.Read,
                TypeRestfulInteraction.Vread,
                TypeRestfulInteraction.Update,
                TypeRestfulInteraction.Delete,
                TypeRestfulInteraction.HistoryInstance,
                TypeRestfulInteraction.HistoryType,
                TypeRestfulInteraction.Create,
                TypeRestfulInteraction.SearchType
            }.Select(o => new ResourceInteractionComponent() { Code = o });
        }

        /// <summary>
        /// Get included resources
        /// </summary>
        protected override IEnumerable<Resource> GetIncludes(CodedObservation resource, IEnumerable<IncludeInstruction> includePaths)
        {
            throw new NotImplementedException(m_localizationService.GetString("error.type.NotImplementedException"));
        }

        /// <summary>
        /// Get reverse included resources
        /// </summary>
        protected override IEnumerable<Resource> GetReverseIncludes(CodedObservation resource, IEnumerable<IncludeInstruction> reverseIncludePaths)
        {
            throw new NotImplementedException(m_localizationService.GetString("error.type.NotImplementedException"));
        }

        public override StructureDefinition GetStructureDefinition()
        {
            var retVal = base.GetStructureDefinition();

            retVal.ConstrainIdentifier<Act>();
            retVal.ConstrainField("verificationStatus")
                .WithDefinition("When the condition or set to `Nullified` this is fixed to `enteredInError`")
                .Mapping<CodedObservation>(o => o.StatusConcept);

            retVal.ConstrainField("clinicalStatus")
                .WithDefinition("Clinical status maps `active`=`Active`, `resolved`=`Completed`, `inactive`=`Inactive`")
                .Mapping<CodedObservation>(o => o.StatusConcept);

            retVal.ConstrainField("onset[x]")
                .WithType(FHIRAllTypes.Period)
                .WithDefinition("Mapped to `startTime` and `stopTime` on the act")
                .Mapping<CodedObservation>(o => o.StartTime)
                .Mapping<CodedObservation>(o => o.StopTime);

            retVal.ConstrainField("recordedDate")
                .Mapping<CodedObservation>(o => o.CreationTime);

            retVal.ConstrainField("patient")
                .WithType(FHIRAllTypes.Reference, ResourceType.Patient)
                .Mapping<CodedObservation>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.RecordTarget)).FirstOrDefault().PlayerEntity);

            retVal.ConstrainField("asserter")
                .WithType(FHIRAllTypes.Reference, ResourceType.Practitioner)
                .Mapping<CodedObservation>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Authororiginator)).FirstOrDefault().PlayerEntity);

            retVal.ConstrainField("type")
                .WithDefinition("When the `TypeConcept` is `DINT`,`FINT`,`EINT` this is fixed to `intolerance` when `DALG`,`FALG`,`EALG` then `allergy`")
                .Mapping<CodedObservation>(o => o.TypeConcept);

            retVal.ConstrainField("category")
                .WithDefinition("When the `TypeConcept` is `DINT` or `DALG` then `Medication`, `FALG` or `FINT` then `Food` and `EINT` or `EALG` then `Environment`")
                .Mapping<CodedObservation>(o => o.TypeConcept);

            retVal.ConstrainField("criticality")
                .WithDefinition("Carries the value of the component observation for `Severity`")
                .Mapping<CodedObservation>(o => (o.Relationships.Where(e => e.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasComponent) && e.TargetAct.TypeConcept.Mnemonic == nameof(ObservationTypeKeys.Severity)).FirstOrDefault().TargetAct as CodedObservation).Value);

            retVal.ConstrainField("reaction")
                .WithDefinition("Grouped by the manifestation relationships on the allergy act")
                .WithMinOccurs(0)
                .WithMaxOccurs("*")
                .Mapping<CodedObservation>(o => o.Relationships.Where(e => e.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasManifestation) && e.TargetAct.TypeConcept.Mnemonic == nameof(ObservationTypeKeys.Symptom)).FirstOrDefault().TargetAct as CodedObservation);

            retVal.ConstrainField("reaction.onset")
                .Mapping<CodedObservation>(o => o.Relationships.Where(e => e.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasManifestation) && e.TargetAct.TypeConcept.Mnemonic == nameof(ObservationTypeKeys.Symptom)).FirstOrDefault().TargetAct.ActTime);

            retVal.ConstrainField("reaction.manifestation")
                .Mapping<CodedObservation>(o => (o.Relationships.Where(e => e.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasManifestation) && e.TargetAct.TypeConcept.Mnemonic == nameof(ObservationTypeKeys.Symptom)).FirstOrDefault().TargetAct as CodedObservation).Value);

            retVal.ConstrainField("reaction.severity")
                .Mapping<CodedObservation>(o => (o.Relationships.Where(e => e.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasManifestation) && e.TargetAct.TypeConcept.Mnemonic == nameof(ObservationTypeKeys.Symptom)).FirstOrDefault().TargetAct.Relationships.Where(r=>r.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasComponent) && r.TargetAct.TypeConcept.Mnemonic == nameof(ObservationTypeKeys.Severity)).FirstOrDefault().TargetAct as CodedObservation).Value);

            retVal.ConstrainField("code")
                .Mapping<CodedObservation>(o => o.Value);

            retVal.ConstrainField("recorder")
                .WithType(FHIRAllTypes.Reference, ResourceType.Practitioner)
                .Mapping<CodedObservation>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Authororiginator)).FirstOrDefault().PlayerEntity);

            retVal.ConstrainField("encounter")
                .WithType(FHIRAllTypes.Reference, ResourceType.Encounter)
                .WithDefinition("Encounter may not be present on reported allergies or intolerances")
                .Mapping<CodedObservation>(o => o.Relationships.Where(r => r.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasComponent) && r.SourceEntity.ClassConcept.Mnemonic == nameof(ActClassKeys.Encounter)).FirstOrDefault().SourceEntity as PatientEncounter);

            retVal.ConstrainField("asserter").NotSupported();
            retVal.ConstrainField("lastOccurrence").NotSupported();

            retVal.ConstrainField("note")
                .Mapping<CodedObservation>(o => o.Notes);

            retVal.ConstrainField("reaction.description").NotSupported();
            retVal.ConstrainField("reaction.onset").NotSupported();
            retVal.ConstrainField("reaction.exposureRoute").NotSupported();
            retVal.ConstrainField("reaction.note").NotSupported();
            retVal.ConstrainField("reaction.substance").NotSupported();
            return retVal;
        }
    }
}