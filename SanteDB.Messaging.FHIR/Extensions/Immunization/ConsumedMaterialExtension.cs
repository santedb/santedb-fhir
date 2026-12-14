using Hl7.Fhir.Model;
using Hl7.Fhir.Utility;
using SanteDB.Core.Model;
using SanteDB.Core.Model.Acts;
using SanteDB.Core.Model.Constants;
using SanteDB.Core.Model.Entities;
using SanteDB.Core.Model.Interfaces;
using SanteDB.Core.Services;
using SanteDB.Messaging.FHIR.Configuration;
using SanteDB.Messaging.FHIR.Util;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;

namespace SanteDB.Messaging.FHIR.Extensions.Immunization
{
    /// <summary>
    /// Consumed materials handler
    /// </summary>
    [DisplayName("Consumed Material")]
    [System.ComponentModel.Description("Provides a direct reference to Materials or Substances that were directly consumed in the execution of this event")]
    public class ConsumedMaterialExtension : IFhirExtensionHandlerEx
    {
        private readonly FhirServiceConfigurationSection m_configuration;

        /// <summary>
        /// DI ctor
        /// </summary>
        public ConsumedMaterialExtension(IConfigurationManager configurationManager)
        {
            this.m_configuration = configurationManager.GetSection<FhirServiceConfigurationSection>();
        }

        // consumed quantity
        private readonly string ConsumedQuantityExtensionUrl = $"{FhirConstants.SanteDBProfile}/extensions/consumed-material#consumed-quantity";

        // consumed quantity
        private readonly string ConsumedMaterialExtensionUrl = $"{FhirConstants.SanteDBProfile}/extensions/consumed-material#consumed-material";

        /// <inheritdoc/>
        public virtual Uri Uri => new Uri($"{FhirConstants.SanteDBProfile}/extensions/immunization-consumed-material");

        /// <inheritdoc/>
        public Uri ProfileUri => new Uri(FhirConstants.SanteDBProfile);

        /// <inheritdoc/>
        public virtual ResourceType? AppliesTo => ResourceType.Immunization;

        /// <inhertidoc/>
        public FHIRAllTypes ValueType => FHIRAllTypes.Extension;
        
        /// <inheritdic/>
        public bool IsModifier => false;

        /// <inheritdoc/>
        public IEnumerable<Extension> Construct(IAnnotatedResource modelObject)
        {
            if (modelObject is SubstanceAdministration adm &&
                adm.LoadProperty(o => o.Participations).Any(p => p.ParticipationRoleKey == ActParticipationKeys.Consumable))
            {

                foreach (var prod in adm.Participations.Where(p => p.ParticipationRoleKey == ActParticipationKeys.Consumable))
                {
                    yield return new Extension(Uri.ToString(), null)
                    {
                        Extension = new List<Extension>()
                        {
                            new Extension(ConsumedMaterialExtensionUrl,  DataTypeConverter.CreateNonVersionedReference<Hl7.Fhir.Model.Medication>(prod.LoadProperty(o => o.PlayerEntity))),
                            new Extension(ConsumedQuantityExtensionUrl, new FhirDecimal(prod.Quantity))
                        }
                    };
                }
            }
        }

        /// <inheritdoc/>
        public bool Parse(Extension fhirExtension, IdentifiedData modelObject)
        {
            if (modelObject is SubstanceAdministration sbadm &&
                fhirExtension.Value == null &&
                fhirExtension.Extension.Find(o => o.Url == this.ConsumedMaterialExtensionUrl)?.Value is ResourceReference rr)
            {
                var resolved = DataTypeConverter.ResolveEntity<ManufacturedMaterial>(rr, (Resource)fhirExtension.Annotation<Hl7.Fhir.Model.Immunization>() ?? fhirExtension.Annotation<Hl7.Fhir.Model.MedicationAdministration>());
                if (resolved == null || resolved.DeterminerConceptKey != DeterminerKeys.Specific)
                {
                    return false;
                }

                var quantity = fhirExtension.Extension.Find(o => o.Url == ConsumedQuantityExtensionUrl)?.Value as FhirDecimal;

                var existing = sbadm.LoadProperty(o => o.Participations).FirstOrDefault(o => o.ParticipationRoleKey == ActParticipationKeys.Consumable && o.PlayerEntityKey == resolved.Key);
                if(existing == null)
                {
                    sbadm.Participations.Add(new ActParticipation(ActParticipationKeys.Consumable, resolved)
                    {
                        Quantity = (int?)quantity?.Value
                    });
                }
                else
                {
                    existing.BatchOperation = Core.Model.DataTypes.BatchOperationType.Update;
                    existing.Quantity = (int?)quantity?.Value ?? existing.Quantity;
                }
                return true;
            }
            return false;
        }
    }
}
