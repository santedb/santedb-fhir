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
using Hl7.Fhir.Model;
using SanteDB.Core.Diagnostics;
using SanteDB.Core.Model.Acts;
using SanteDB.Core.Model.Constants;
using SanteDB.Core.Model.DataTypes;
using SanteDB.Core.Model.Entities;
using SanteDB.Core.Model.Query;
using SanteDB.Core.Security.Services;
using SanteDB.Core.Services;
using SanteDB.Messaging.FHIR.Util;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using static Hl7.Fhir.Model.CapabilityStatement;

namespace SanteDB.Messaging.FHIR.Handlers
{
    /// <summary>
    /// Resource handler for immunization classes.
    /// </summary>
    public class ImmunizationResourceHandler : RepositoryResourceHandlerBase<Immunization, SubstanceAdministration>
    {
        private readonly Guid INITIAL_IMMUNIZATION = Guid.Parse("f3be6b88-bc8f-4263-a779-86f21ea10a47");
        private readonly Guid IMMUNIZATION = Guid.Parse("6e7a3521-2967-4c0a-80ec-6c5c197b2178");
        private readonly Guid BOOSTER_IMMUNIZATION = Guid.Parse("0331e13f-f471-4fbd-92dc-66e0a46239d5");
        private readonly Tracer m_tracer = Tracer.GetTracer(typeof(ImmunizationResourceHandler));
        private readonly IRepositoryService<Material> m_materialRepository;
        private readonly IRepositoryService<ManufacturedMaterial> m_manufacturedMaterialRepository;
        private readonly IRepositoryService<ActRelationship> m_relationshipRepository;

        /// <summary>
        /// Create a new resource handler
        /// </summary>
        public ImmunizationResourceHandler(IRepositoryService<SubstanceAdministration> repo,
            ILocalizationService localizationService,
            IRepositoryService<Material> materialService,
            IRepositoryService<ManufacturedMaterial> manufactedMaterialService,
            IRepositoryService<ActRelationship> actRelationshipRepository, 
            IPolicyEnforcementService pepService) : base(repo, localizationService, pepService)
        {
            this.m_materialRepository = materialService;
            this.m_manufacturedMaterialRepository = manufactedMaterialService;
            this.m_relationshipRepository = actRelationshipRepository;
        }

        /// <summary>
        /// Can map object
        /// </summary>
        public override bool CanMapObject(object instance) => instance is Immunization ||
            instance is SubstanceAdministration sbadm && (sbadm.TypeConceptKey == BOOSTER_IMMUNIZATION || sbadm.TypeConceptKey == INITIAL_IMMUNIZATION || sbadm.TypeConceptKey == IMMUNIZATION);

        /// <summary>
        /// Maps the substance administration to FHIR.
        /// </summary>
        /// <param name="model">The model.</param>
        /// <returns>Returns the mapped FHIR resource.</returns>
        protected override Immunization MapToFhir(SubstanceAdministration model)
        {
            var retVal = DataTypeConverter.CreateResource<Immunization>(model);

            retVal.DoseQuantity = new Quantity()
            {
                Unit = DataTypeConverter.ToFhirCodeableConcept(model.DoseUnitKey, FhirConstants.DefaultQuantityUnitSystem)?.GetCoding().Code ??
                    model.LoadProperty(o => o.DoseUnit)?.Mnemonic,
                Value = model.DoseQuantity
            };

            retVal.RecordedElement = new FhirDateTime(model.ActTime.Value); // TODO: This is probably not the best place to put this?
            retVal.Route = DataTypeConverter.ToFhirCodeableConcept(model.RouteKey);
            retVal.Site = DataTypeConverter.ToFhirCodeableConcept(model.SiteKey);
            switch (model.StatusConceptKey?.ToString().ToUpper())
            {
                case StatusKeyStrings.Completed:
                    if (model.IsNegated)
                    {
                        retVal.Status = Immunization.ImmunizationStatusCodes.NotDone;
                        retVal.StatusReason = DataTypeConverter.ToFhirCodeableConcept(model.ReasonConceptKey);

                    }
                    else
                    {
                        retVal.Status = Immunization.ImmunizationStatusCodes.Completed;
                        retVal.ReasonCode = new List<CodeableConcept>() { DataTypeConverter.ToFhirCodeableConcept(model.ReasonConceptKey) };
                    }

                    break;

                case StatusKeyStrings.Nullified:
                    retVal.Status = Immunization.ImmunizationStatusCodes.EnteredInError;
                    break;
            }

            // Material
            var matPtcpt = model.LoadProperty(o => o.Participations).FirstOrDefault(o => o.ParticipationRoleKey == ActParticipationKeys.Consumable) ??
                model.LoadProperty(o => o.Participations).FirstOrDefault(o => o.ParticipationRoleKey == ActParticipationKeys.Product);
            if (matPtcpt != null)
            {
                var matl = matPtcpt.LoadProperty<Material>(nameof(ActParticipation.PlayerEntity));
                retVal.VaccineCode = DataTypeConverter.ToFhirCodeableConcept(matl.TypeConceptKey);
                retVal.ExpirationDateElement = matl.ExpiryDate.HasValue ? DataTypeConverter.ToFhirDate(matl.ExpiryDate) : null;
                retVal.LotNumber = (matl as ManufacturedMaterial)?.LotNumber;
            }
            else
            {
                retVal.ExpirationDate = null;
            }

            // RCT
            var rct = model.Participations.FirstOrDefault(o => o.ParticipationRoleKey == ActParticipationKeys.RecordTarget);
            if (rct != null)
            {
                retVal.Patient = DataTypeConverter.CreateNonVersionedReference<Patient>(rct.LoadProperty<Entity>("PlayerEntity"));
            }

            // Performer
            retVal.Performer.AddRange(model.Participations.Where(c => c.ParticipationRoleKey == ActParticipationKeys.Performer).Select(c => new Immunization.PerformerComponent
            {
                Actor = DataTypeConverter.CreateNonVersionedReference<Practitioner>(c.LoadProperty<Entity>(nameof(ActParticipation.PlayerEntity)))
            }));

            // Protocol
            foreach (var itm in model.LoadProperty(o => o.Protocols))
            {
                Immunization.ProtocolAppliedComponent protocol = new Immunization.ProtocolAppliedComponent();
                var dbProtocol = itm.LoadProperty<Protocol>(nameof(ActProtocol.Protocol));
                protocol.DoseNumber = new PositiveInt(model.SequenceId);
                // Protocol lookup
                protocol.Series = dbProtocol?.Name;
                retVal.ProtocolApplied.Add(protocol);
            }

            // Encounter
            var encounter = this.m_relationshipRepository.Find(o => o.RelationshipTypeKey == ActRelationshipTypeKeys.HasComponent && o.TargetActKey == model.Key && o.SourceEntity.ClassConceptKey == ActClassKeys.Encounter).FirstOrDefault();
            if (encounter != null)
            {
                retVal.Encounter = DataTypeConverter.CreateNonVersionedReference<Encounter>(encounter.LoadProperty(o => o.SourceEntity));
            }
            return retVal;
        }

        /// <summary>
        /// Map an immunization FHIR resource to a substance administration.
        /// </summary>
        /// <param name="resource">The resource.</param>
        /// <returns>Returns the mapped model.</returns>
        protected override SubstanceAdministration MapToModel(Immunization resource)
        {
            var substanceAdministration = new SubstanceAdministration
            {
                ActTime = DataTypeConverter.ToDateTimeOffset(resource.RecordedElement).GetValueOrDefault(),
                Notes = DataTypeConverter.ToNote<ActNote>(resource.Text),
                DoseQuantity = resource.DoseQuantity?.Value ?? 0,
                SequenceId = (resource.ProtocolApplied?.FirstOrDefault()?.DoseNumber as PositiveInt)?.Value,
                DoseUnit = resource.DoseQuantity != null ? DataTypeConverter.ToConcept<String>(resource.DoseQuantity.Unit, string.IsNullOrWhiteSpace(resource.DoseQuantity.System) ? FhirConstants.DefaultQuantityUnitSystem : resource.DoseQuantity.System) : null,
                Identifiers = resource.Identifier?.Select(DataTypeConverter.ToActIdentifier).ToList(),
                Key = Guid.NewGuid(),
                MoodConceptKey = ActMoodKeys.Eventoccurrence,
                StatusConceptKey = resource.Status == Immunization.ImmunizationStatusCodes.Completed ? StatusKeys.Completed : resource.Status == Immunization.ImmunizationStatusCodes.EnteredInError ? StatusKeys.Nullified : StatusKeys.Completed,
                IsNegated = resource.Status == Immunization.ImmunizationStatusCodes.NotDone,
                RouteKey = DataTypeConverter.ToConcept(resource.Route)?.Key,
                SiteKey = DataTypeConverter.ToConcept(resource.Site)?.Key,
                Participations = new List<ActParticipation>(),
                Relationships = new List<ActRelationship>()
            };

            substanceAdministration.Extensions = resource.Extension?.Select(o => DataTypeConverter.ToActExtension(o, substanceAdministration, false)).Concat(resource.ModifierExtension.Select(o => DataTypeConverter.ToActExtension(o, substanceAdministration, true))).ToList();

            // Allow for fetching of existing via ID
            if (!Guid.TryParse(resource.Id, out var key))
            {
                key = Guid.NewGuid();
            }
            else
            {
                foreach (var vid in substanceAdministration.Identifiers.Where(i => i.LoadProperty(o => o.IdentityDomain).IsUnique))
                {
                    var existingKey = this.QueryInternal(o => o.Identifiers.Where(i => i.IdentityDomainKey == vid.IdentityDomainKey).Any(i => i.Value == vid.Value)).Select(o => o.Key).FirstOrDefault();
                    if (existingKey.HasValue)
                    {
                        key = existingKey.Value;
                        break;
                    }
                }
            }
            substanceAdministration.Key = key;
            DataTypeConverter.SetModelPolicies(substanceAdministration, resource.Meta?.Security);

            // Patient
            if (resource.Patient != null)
            {
                var patient = DataTypeConverter.ResolveEntity<SanteDB.Core.Model.Roles.Patient>(resource.Patient, resource);
                substanceAdministration.Participations.Add(new ActParticipation(ActParticipationKeys.RecordTarget, patient));

            }

            // Encounter
            if (resource.Encounter != null)
            {
                var encounter = DataTypeConverter.ResolveEntity<PatientEncounter>(resource.Encounter, resource);
                substanceAdministration.Relationships.Add(new ActRelationship(ActRelationshipTypeKeys.HasComponent, substanceAdministration.Key)
                {
                    SourceEntityKey = encounter.Key
                });
            }

            substanceAdministration.Participations.AddRange(resource.Performer.Select(c => new ActParticipation(ActParticipationKeys.Performer, Guid.Parse(c.Actor.Reference.Substring(9)))));

            // Find the material that was issued
            if (resource.VaccineCode != null)
            {
                var concept = DataTypeConverter.ToConcept(resource.VaccineCode);

                if (concept == null)
                {
                    this.m_traceSource.TraceWarning("Ignoring administration {0} don't have concept mapped", resource.VaccineCode);
                    return null;
                }

                // Get the material
                var material = this.m_materialRepository.Find(m => m.TypeConceptKey == concept.Key).FirstOrDefault();
                if (material == null)
                {
                    this.m_traceSource.TraceWarning("Ignoring administration {0} don't have material registered for {1}", resource.VaccineCode, concept?.Mnemonic);
                    return null;
                }

                substanceAdministration.Participations.Add(new ActParticipation(ActParticipationKeys.Product, material.Key));

                if (resource.LotNumber != null)
                {
                    // TODO: Need to also find where the GTIN is kept
                    var manufacturedMaterial = this.m_manufacturedMaterialRepository
                        .Find(o => o.LotNumber == resource.LotNumber && o.Relationships.Any(r => r.SourceEntityKey == material.Key && r.RelationshipTypeKey == EntityRelationshipTypeKeys.Instance))
                        .FirstOrDefault();

                    if (manufacturedMaterial != null)
                    {
                        substanceAdministration.Participations.Add(new ActParticipation(ActParticipationKeys.Consumable, manufacturedMaterial.Key) { Quantity = 1 });
                    }

                }

                // Get dose units
                if (substanceAdministration.DoseQuantity == 0)
                {
                    substanceAdministration.DoseQuantity = 1;
                    substanceAdministration.DoseUnitKey = material.QuantityConceptKey;
                }

                substanceAdministration.TypeConceptKey = this.IMMUNIZATION;
            }

            return substanceAdministration;
        }

        /// <summary>
        /// Query for substance administrations.
        /// </summary>
        /// <param name="query">The query to be executed</param>
        /// <param name="fhirParameters">The fhir parameters provided in the query.</param>
        /// <param name="hdsiParameters">The translated hdsi parameters that can be executed by the query.</param>
        /// <returns>Returns the list of models which match the given parameters.</returns>
        protected override IQueryResultSet<SubstanceAdministration> QueryInternal(System.Linq.Expressions.Expression<Func<SubstanceAdministration, bool>> query, NameValueCollection fhirParameters = null, NameValueCollection hdsiParameters = null)
        {
            var typeConcepts = new Guid[]
            {
                INITIAL_IMMUNIZATION,
                IMMUNIZATION,
                BOOSTER_IMMUNIZATION
            };

            var obsoletionReference = System.Linq.Expressions.Expression.MakeBinary(System.Linq.Expressions.ExpressionType.Equal, System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.MakeMemberAccess(query.Parameters[0], typeof(SubstanceAdministration).GetProperty(nameof(SubstanceAdministration.StatusConceptKey))), typeof(Guid)), System.Linq.Expressions.Expression.Constant(StatusKeys.Completed));

            var typeReference = System.Linq.Expressions.Expression.Call(
                null,
                (System.Reflection.MethodInfo)typeof(Enumerable).GetGenericMethod(nameof(Enumerable.Contains), new Type[] { typeof(Guid) }, new Type[] { typeof(IEnumerable<Guid>), typeof(Guid) }),
                System.Linq.Expressions.Expression.Constant(typeConcepts),
                System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.MakeMemberAccess(query.Parameters[0], typeof(SubstanceAdministration).GetProperty(nameof(SubstanceAdministration.TypeConceptKey))), typeof(Guid))
            );

            var moodCodeReferences = System.Linq.Expressions.Expression.MakeBinary(System.Linq.Expressions.ExpressionType.Equal, System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.MakeMemberAccess(query.Parameters[0], typeof(SubstanceAdministration).GetProperty(nameof(SubstanceAdministration.MoodConceptKey))), typeof(Guid)), System.Linq.Expressions.Expression.Constant(ActMoodKeys.Eventoccurrence));

            query = System.Linq.Expressions.Expression.Lambda<Func<SubstanceAdministration, bool>>(
                System.Linq.Expressions.Expression.AndAlso(
                    System.Linq.Expressions.Expression.AndAlso(
                        System.Linq.Expressions.Expression.AndAlso(obsoletionReference, query.Body), typeReference
                    ), moodCodeReferences)
                , query.Parameters);
            return this.m_repository.Find(query);
        }

        /// <summary>
        /// Get interactions
        /// </summary>
        protected override IEnumerable<ResourceInteractionComponent> GetInteractions()
        {
            return new TypeRestfulInteraction[]
            {
                TypeRestfulInteraction.HistoryInstance,
                TypeRestfulInteraction.Read,
                TypeRestfulInteraction.SearchType,
                TypeRestfulInteraction.Vread,
                TypeRestfulInteraction.Create,
                TypeRestfulInteraction.Update,
                TypeRestfulInteraction.Delete
            }.Select(o => new ResourceInteractionComponent() { Code = o });
        }

        /// <summary>
        /// Get included resources
        /// </summary>
        protected override IEnumerable<Resource> GetIncludes(SubstanceAdministration resource, IEnumerable<IncludeInstruction> includePaths)
        {
            throw new NotImplementedException(m_localizationService.GetString("error.type.NotImplementedException"));
        }

        /// <summary>
        /// Get reverse included resources
        /// </summary>
        protected override IEnumerable<Resource> GetReverseIncludes(SubstanceAdministration resource, IEnumerable<IncludeInstruction> reverseIncludePaths)
        {
            throw new NotImplementedException(m_localizationService.GetString("error.type.NotImplementedException"));
        }

        /// <inheritdoc/>
        public override StructureDefinition GetStructureDefinition()
        {
            var retVal = base.GetStructureDefinition();

            retVal.Description = new Markdown("Maps to SubstanceAdministration instances with `MoodConcept`=`EventOccurrence` and a `TypeConcept` of `Immunization`, `InitialImmunization` or `BoosterImmunization`");

            retVal.ConstrainIdentifier<SubstanceAdministration>();

            retVal.ConstrainField("status")
                .WithDefinition("Mapped to `completed`=`StatusKeys.Completed`, `entered-in-error`=`Nullified`, and `not-done` when NegationInd = true")
                .Mapping<SubstanceAdministration>(o => o.StatusConcept)
                .Mapping<SubstanceAdministration>(o => o.IsNegated);

            retVal.ConstrainField("statusReason")
                .WithDefinition("Always mapped to a coded concept in ActReason")
                .Mapping<SubstanceAdministration>(o => o.ReasonConcept);

            retVal.ConstrainField("vaccineCode")
                .WithDefinition("The most appropriate `TypeConcept` on the `Product` administered relationship")
                .WithMustSupport()
                .Mapping<SubstanceAdministration>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Consumable)).FirstOrDefault().PlayerEntity.Relationships.Where(r=>r.RelationshipType.Mnemonic == nameof(EntityRelationshipTypeKeys.Instance)).FirstOrDefault().SourceEntity.Relationships.Where(r=>r.RelationshipType.Mnemonic == nameof(EntityRelationshipTypeKeys.HasGenerialization)).FirstOrDefault().TargetEntity.TypeConcept)
                .Mapping<SubstanceAdministration>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Product)).FirstOrDefault().PlayerEntity.TypeConcept);

            retVal.ConstrainField("patient")
                .WithMustSupport()
                .WithType(FHIRAllTypes.Reference, ResourceType.Patient)
                .Mapping<SubstanceAdministration>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.RecordTarget)).FirstOrDefault().PlayerEntity);

            retVal.ConstrainField("encounter")
                .WithMustSupport()
                .WithDefinition("Must be supplied if part of an encounter - encounter must be registered with SanteDB instance")
                .WithType(FHIRAllTypes.Reference, ResourceType.Encounter)
                .Mapping<SubstanceAdministration>(o => o.Relationships.Where(r => r.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.HasComponent)).FirstOrDefault().SourceEntity);

            retVal.ConstrainField("occurrence[x]")
                .WithMustSupport()
                .WithMinOccurs(1)
                .WithMaxOccurs("1")
                .WithDefinition("The date/time of the occurence or the back-entry time")
                .WithType(FHIRAllTypes.DateTime)
                .Mapping<SubstanceAdministration>(o => o.ActTime);


            retVal.ConstrainField("recorded")
                .Mapping<SubstanceAdministration>(o => o.CreationTime);

            retVal.ConstrainField("primarySource")
                .WithMaxOccurs("0")
                .WithDefinition("Not supported");

            retVal.ConstrainField("reportOrigin")
                .WithMaxOccurs("0")
                .WithDefinition("Not supported");

            retVal.ConstrainField("location")
                .WithType(FHIRAllTypes.Reference, ResourceType.Location)
                .Mapping<SubstanceAdministration>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Location)).FirstOrDefault().PlayerEntity);

            retVal.ConstrainField("manufacturer")
                .WithDefinition("Only provided for done immunizations with a registered consumable - submitters are required to ensure that the organization is registered")
                .WithType(FHIRAllTypes.Reference, ResourceType.Organization)
                .Mapping<SubstanceAdministration>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Consumable)).FirstOrDefault().PlayerEntity.Relationships.Where(r => r.RelationshipType.Mnemonic == nameof(EntityRelationshipTypeKeys.Instance)).FirstOrDefault().SourceEntity.Relationships.Where(r => r.RelationshipType.Mnemonic == nameof(EntityRelationshipTypeKeys.ManufacturedProduct)).FirstOrDefault().SourceEntity);

            retVal.ConstrainField("lotNumber")
                .Mapping<SubstanceAdministration>(o => (o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Consumable)).FirstOrDefault().PlayerEntity as ManufacturedMaterial).LotNumber);

            retVal.ConstrainField("expirationDate")
                .Mapping<SubstanceAdministration>(o => (o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Consumable)).FirstOrDefault().PlayerEntity as ManufacturedMaterial).ExpiryDate);

            retVal.ConstrainField("site")
                .WithDefinition("Required for non-back-entered data")
                .Mapping<SubstanceAdministration>(o => o.Site);

            retVal.ConstrainField("route")
                .WithDefinition("Required for non-back-entere data")
                .Mapping<SubstanceAdministration>(o => o.Route);

            retVal.ConstrainField("doseQuantity.value")
                .Mapping<SubstanceAdministration>(o => o.DoseQuantity);
            retVal.ConstrainField("doseQuantity.unit")
                .Mapping<SubstanceAdministration>(o => o.DoseUnit.ReferenceTerms.FirstOrDefault().ReferenceTerm.Mnemonic);
            retVal.ConstrainField("doseQuantity.system")
                .Mapping<SubstanceAdministration>(o => o.DoseUnit.ReferenceTerms.FirstOrDefault().ReferenceTerm.CodeSystem.Url);

            retVal.ConstrainField("performer.function")
                .NotSupported();
            
            retVal.ConstrainField("performer.actor")
                .WithType(FHIRAllTypes.Reference, ResourceType.Practitioner)
                .Mapping<SubstanceAdministration>(o => o.Participations.Where(p => p.ParticipationRole.Mnemonic == nameof(ActParticipationKeys.Performer)).FirstOrDefault().PlayerEntity);

            retVal.ConstrainField("note")
                .WithDefinition("Free-text notes taken about the administration event specifically (separate from visit summary note)")
                .WithMinOccurs(0)
                .WithMaxOccurs("*");
            retVal.ConstrainField("note.text")
                .Mapping<SubstanceAdministration>(o => o.Notes.FirstOrDefault().Text);
            retVal.ConstrainField("note.authorReference")
                .Mapping<SubstanceAdministration>(o => o.Notes.FirstOrDefault().Author);

            retVal.ConstrainField("reasonCode")
                .NotSupported("Not supported - see `statusReason`");

            retVal.ConstrainField("reasonReference")
                .NotSupported();

            retVal.ConstrainField("isSubpotent").NotSupported();

            retVal.ConstrainField("subpotentReason").NotSupported();

            retVal.ConstrainField("education").NotSupported();

            retVal.ConstrainField("programEligibility").NotSupported();

            retVal.ConstrainField("programEligibility").NotSupported();

            retVal.ConstrainField("fundingSource").NotSupported();

            retVal.ConstrainField("reaction")
                .NotSupported("For creating - post an `AdverseEvent` referencing this Immunization entry - on read is populated as a reference");

            retVal.ConstrainField("reaction.date")
                .WithMaxOccurs("0")
                .Mapping<SubstanceAdministration>(o => o.Relationships.Where(r => r.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.RefersTo)).FirstOrDefault().SourceEntity.ActTime);
            retVal.ConstrainField("reaction.detail")
                .WithMaxOccurs("0")
                .Mapping<SubstanceAdministration>(o => o.Relationships.Where(r => r.RelationshipType.Mnemonic == nameof(ActRelationshipTypeKeys.RefersTo)).FirstOrDefault().SourceEntity as CodedObservation);
            retVal.ConstrainField("protocolApplied.series")
                .WithDefinition("Must be a registered protocol in this SanteDB instance")
                .Mapping<SubstanceAdministration>(o => o.Protocols.FirstOrDefault().Protocol.Name);
            retVal.ConstrainField("protocolApplied.doseNumber[x]")
                .WithDefinition("Must be a recognized step ID")
                .WithType(FHIRAllTypes.DateTime)
                .Mapping<SubstanceAdministration>(o => o.SequenceId)
                .Mapping<SubstanceAdministration>(o => o.Protocols.First().Sequence);

            retVal.ConstrainField("protocolApplied.authority").NotSupported();
            retVal.ConstrainField("protocolApplied.targetDisease").NotSupported();
            retVal.ConstrainField("protocolApplied.seriesDoses[x]").NotSupported();
            return retVal;
        }
    }
}